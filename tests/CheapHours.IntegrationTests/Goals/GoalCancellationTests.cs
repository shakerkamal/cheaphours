using CheapHours.Core.Commands;
using CheapHours.Core.Devices;
using CheapHours.Core.Goals;
using CheapHours.Core.Ids;
using CheapHours.Core.Prices;
using CheapHours.Host.Goals;
using CheapHours.Host.Prices;
using CheapHours.IntegrationTests.Infrastructure;
using CheapHours.Persistence;
using CheapHours.Persistence.Commands;
using CheapHours.Persistence.Devices;
using CheapHours.Persistence.Goals;
using CheapHours.Persistence.Plans;
using CheapHours.Persistence.Prices;
using CheapHours.Planning;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MongoDB.Bson;

namespace CheapHours.IntegrationTests.Goals;

/// <summary>
/// Cancelling a goal through the shared planning path (charging-goals spec: cancelling a goal ends its plan, cancels its
/// unsent commands, stops charging under way, and is atomic).
/// </summary>
public sealed class GoalCancellationTests(MongoFixture mongo) : IAsyncLifetime
{
    private const string Traceparent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";
    private static readonly OwnerId Owner = OwnerId.Parse("own_demo");
    private static readonly DateTimeOffset Evening = new(2026, 11, 3, 18, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Departure = new(2026, 11, 4, 7, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _time = new(Evening);
    private readonly string _zone = "Z" + SharedDatabases.NewSuffix();
    private IMongoDatabase _database = null!;
    private DeviceId _vehicle;
    private DeviceId _charger;
    private Func<Task>? _beforeFirstCancelWrite;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private CommandStore Commands => new(_database);

    private PlanStore Plans => new(_database);

    public async ValueTask InitializeAsync()
    {
        _database = await SharedDatabases.GetAsync(mongo, nameof(GoalCancellationTests));
        var clock = new FakeTimeProvider(Evening.AddDays(-1));
        _vehicle = await DeviceAsync(clock, "carcloud", "veh-" + _zone, DeviceType.Vehicle, new DeviceAttributes(batteryCapacityWh: 60_000));
        _charger = await DeviceAsync(clock, "ocpp", "cp-" + _zone, DeviceType.Charger, new DeviceAttributes(maxPowerW: 11_000));

        // 70 % to 80 % of 60 kWh needs three slots at 11 kW: 18:15 and 18:30 (one run), then 19:00.
        await ChargeAsync(70.0);
        await PricesAsync(Evening, Evening.AddHours(5), 300m);
        await _database.GetCollection<BsonDocument>(MongoIndexes.Prices).DeleteManyAsync(
            new BsonDocument { { "zone", _zone }, { "start", new BsonDocument("$in", new BsonArray { Evening.AddMinutes(15).UtcDateTime, Evening.AddMinutes(30).UtcDateTime, Evening.AddHours(1).UtcDateTime }) } },
            Ct);
        foreach (var cheap in new[] { Evening.AddMinutes(15), Evening.AddMinutes(30), Evening.AddHours(1) })
        {
            await PricesAsync(cheap, cheap.AddMinutes(15), 10m);
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    // charging-goals: "Goal with a draft only".
    [Fact]
    public async Task Draft_only_goal_is_cancelled_into_a_new_version_without_commands()
    {
        var planned = await CreateAsync();
        _time.Advance(TimeSpan.FromMinutes(1));

        var cancelled = Assert.IsType<CancelOutcome.Cancelled>(await Service().CancelAsync(Owner, planned.Goal.Goal.Id, Ct));

        Assert.Equal((2, PlanStatus.Cancelled, PlanReason.Cancelled), (cancelled.Plan.Plan.Version, cancelled.Plan.Plan.Status, cancelled.Plan.Reason));
        Assert.Empty(cancelled.Plan.Plan.Slots);
        Assert.Empty(cancelled.Commands);
        Assert.Equal(_time.GetUtcNow(), cancelled.Goal.CancelledAt);
        Assert.Equal([PlanStatus.Superseded, PlanStatus.Cancelled], (await Plans.ListVersionsAsync(planned.Goal.Goal.Id, Ct)).Select(v => v.Plan.Status));
        Assert.Empty(await Commands.ListForPlanAsync(planned.Plan.Plan.Id, Ct));
    }

    // charging-goals: "Start still pending".
    [Fact]
    public async Task Pending_commands_are_cancelled_and_nothing_is_sent()
    {
        var (planned, _) = await ConfirmedAsync();

        var cancelled = Assert.IsType<CancelOutcome.Cancelled>(await Service().CancelAsync(Owner, planned.Goal.Goal.Id, Ct));

        Assert.Empty(cancelled.Commands);
        var commands = await Commands.ListForPlanAsync(planned.Plan.Plan.Id, Ct);
        Assert.Equal(4, commands.Count);
        Assert.All(commands, c => Assert.Equal(CommandState.Cancelled, c.Command.State));
        Assert.All(commands, c => Assert.Equal($"Cancelled by {planned.Plan.Plan.Id}:v2", c.Command.History[^1].Reason));
    }

    // charging-goals: "Charging in the current slot".
    [Fact]
    public async Task Charging_under_way_gets_one_stop_due_now_keyed_by_the_cancelled_version_and_the_current_slot()
    {
        var (planned, v1) = await ConfirmedAsync();
        await MoveAsync(v1[0], c => { c.Publish(Evening.AddMinutes(15)); c.Accept(Evening.AddMinutes(15).AddSeconds(2)); c.Confirm(Evening.AddMinutes(16)); });
        _time.SetUtcNow(Evening.AddMinutes(20));

        var cancelled = Assert.IsType<CancelOutcome.Cancelled>(await Service().CancelAsync(Owner, planned.Goal.Goal.Id, Ct));

        var stop = Assert.Single(cancelled.Commands);
        Assert.Equal(
            (CommandType.StopCharging, CommandState.Pending, Evening.AddMinutes(20), $"{planned.Plan.Plan.Id}:v2:slot_2026-11-03T18:15Z:StopCharging", _charger),
            (stop.Command.Request.Type, stop.Command.State, stop.Command.DueAt, stop.Command.IdempotencyKey, stop.Command.Request.DeviceId));
        Assert.Equal(CommandState.Pending, (await Commands.FindAsync(stop.Id, Ct))!.Command.State);
        Assert.Equal(CommandState.Cancelled, (await Commands.FindAsync(v1[1].Id, Ct))!.Command.State);
        Assert.Equal(CommandState.Confirmed, (await Commands.FindAsync(v1[0].Id, Ct))!.Command.State);
    }

    // MongoDB keeps milliseconds: the cancel's answer shows the times that a later read shows.
    [Fact]
    public async Task Cancel_times_are_whole_milliseconds_and_match_what_is_stored()
    {
        var (planned, v1) = await ConfirmedAsync();
        await MoveAsync(v1[0], c => { c.Publish(Evening.AddMinutes(15)); c.Accept(Evening.AddMinutes(15).AddSeconds(2)); c.Confirm(Evening.AddMinutes(16)); });
        _time.SetUtcNow(Evening.AddMinutes(20).AddTicks(1_234_567));
        var expected = Evening.AddMinutes(20).AddMilliseconds(123);

        var cancelled = Assert.IsType<CancelOutcome.Cancelled>(await Service().CancelAsync(Owner, planned.Goal.Goal.Id, Ct));

        var stop = Assert.Single(cancelled.Commands);
        Assert.Equal((expected, expected, expected), (cancelled.Goal.CancelledAt!.Value, cancelled.Plan.Plan.MadeAtUtc, stop.Command.DueAt));
        var stored = await new GoalStore(_database).GetAsync(Owner, planned.Goal.Goal.Id, Ct);
        Assert.Equal(cancelled.Goal.CancelledAt, stored!.CancelledAt);
        Assert.Equal(stop.Command.DueAt, (await Commands.FindAsync(stop.Id, Ct))!.Command.DueAt);
    }

    // charging-goals: "Start already sent" and "Start sent but not yet confirmed".
    [Theory]
    [InlineData(CommandState.Sent)]
    [InlineData(CommandState.Reconciling)]
    public async Task Start_handed_to_the_charger_finishes_and_gets_a_stop_due_at_once(CommandState state)
    {
        var (planned, v1) = await ConfirmedAsync();
        await MoveAsync(v1[0], c =>
        {
            c.Publish(Evening.AddMinutes(15));
            c.Accept(Evening.AddMinutes(15).AddSeconds(2));
            if (state == CommandState.Reconciling)
            {
                c.TimeOut(Evening.AddMinutes(16));
            }
        });
        _time.SetUtcNow(Evening.AddMinutes(17));

        var cancelled = Assert.IsType<CancelOutcome.Cancelled>(await Service().CancelAsync(Owner, planned.Goal.Goal.Id, Ct));

        Assert.Equal(Evening.AddMinutes(17), Assert.Single(cancelled.Commands).Command.DueAt);
        Assert.Equal(state, (await Commands.FindAsync(v1[0].Id, Ct))!.Command.State);
    }

    // charging-goals: "Start being handed to the charger": the claim lands between the read and the write.
    [Fact]
    public async Task Start_claimed_between_the_read_and_the_write_is_left_and_the_retry_adds_a_stop()
    {
        var (planned, v1) = await ConfirmedAsync();
        await MoveAsync(v1[0], c => c.Publish(Evening.AddMinutes(15)));
        _time.SetUtcNow(Evening.AddMinutes(16));
        _beforeFirstCancelWrite = async () =>
            Assert.NotNull(await Commands.TryClaimAsync(v1[0].Id, "worker-0", _time.GetUtcNow(), TimeSpan.FromSeconds(45), Ct));

        var cancelled = Assert.IsType<CancelOutcome.Cancelled>(await Service().CancelAsync(Owner, planned.Goal.Goal.Id, Ct));

        Assert.Equal(2, cancelled.Plan.Plan.Version);
        Assert.Equal(CommandType.StopCharging, Assert.Single(cancelled.Commands).Command.Request.Type);
        Assert.Equal(CommandState.Published, (await Commands.FindAsync(v1[0].Id, Ct))!.Command.State);
        foreach (var other in v1.Skip(1))
        {
            Assert.Equal(CommandState.Cancelled, (await Commands.FindAsync(other.Id, Ct))!.Command.State);
        }
    }

    // charging-goals: "Re-plan races the cancel".
    [Fact]
    public async Task Re_plan_stored_between_the_read_and_the_write_is_cancelled_on_top()
    {
        var (planned, _) = await ConfirmedAsync();
        Assert.IsType<GoalOutcome.Planned>(await Service().ChangeAsync(Owner, planned.Goal.Goal.Id, 90, null, Ct));
        var running = (await Plans.GetRunningAsync(planned.Goal.Goal.Id, Ct))!;
        _beforeFirstCancelWrite = async () =>
        {
            var r = running.Plan;
            var v3 = running with
            {
                Plan = new Plan(r.Id, r.GoalId, r.OwnerId, 3, PlanStatus.Confirmed, r.Slots, r.ExpectedCostEur, r.ArrivalCostEur, r.TargetMissed, r.PricesComplete, _time.GetUtcNow()),
                Reason = PlanReason.PricesPublished,
            };
            Assert.Equal(GoalWriteOutcome.Stored, await new GoalStore(_database).ReplanConfirmedAsync(v3, running, CommandBatch.None, _time.GetUtcNow(), Ct));
        };

        var cancelled = Assert.IsType<CancelOutcome.Cancelled>(await Service().CancelAsync(Owner, planned.Goal.Goal.Id, Ct));

        Assert.Equal(4, cancelled.Plan.Plan.Version);
        Assert.Equal(
            [PlanStatus.Superseded, PlanStatus.Superseded, PlanStatus.Superseded, PlanStatus.Cancelled],
            (await Plans.ListVersionsAsync(planned.Goal.Goal.Id, Ct)).Select(v => v.Plan.Status));
        Assert.Equal(80, (await new GoalStore(_database).GetAsync(Owner, planned.Goal.Goal.Id, Ct))!.Goal.TargetSocPercent);
    }

    // charging-goals: "Traced request".
    [Fact]
    public async Task Stop_and_its_announcement_carry_the_requests_trace()
    {
        var (planned, v1) = await ConfirmedAsync();
        await MoveAsync(v1[0], c => { c.Publish(Evening.AddMinutes(15)); c.Accept(Evening.AddMinutes(15).AddSeconds(2)); });
        _time.SetUtcNow(Evening.AddMinutes(20));

        var cancelled = Assert.IsType<CancelOutcome.Cancelled>(await Service().CancelAsync(Owner, planned.Goal.Goal.Id, Ct, Traceparent));

        var stop = Assert.Single(cancelled.Commands);
        Assert.Equal(Traceparent, (await Commands.FindAsync(stop.Id, Ct))!.Traceparent);
        var announcement = await _database.GetCollection<BsonDocument>(MongoIndexes.Outbox).Find(new BsonDocument("commandId", stop.Id.Value)).SingleAsync(Ct);
        Assert.Equal(("CommandRequested", Traceparent), (announcement["type"].AsString, announcement["traceparent"].AsString));
    }

    [Fact]
    public async Task Goal_that_is_cancelled_departed_or_another_owners_is_refused_and_unchanged()
    {
        var planned = await CreateAsync();
        var service = Service();

        Assert.IsType<CancelOutcome.NotFound>(await service.CancelAsync(OwnerId.Parse("own_other"), planned.Goal.Goal.Id, Ct));
        Assert.IsType<CancelOutcome.NotFound>(await service.CancelAsync(Owner, GoalId.Parse("goal_missing"), Ct));
        Assert.IsType<CancelOutcome.Cancelled>(await service.CancelAsync(Owner, planned.Goal.Goal.Id, Ct));
        var again = Assert.IsType<CancelOutcome.Conflict>(await service.CancelAsync(Owner, planned.Goal.Goal.Id, Ct));
        Assert.Contains("already cancelled", again.Detail, StringComparison.Ordinal);
        Assert.Equal(2, (await Plans.GetCurrentAsync(planned.Goal.Goal.Id, Ct))!.Plan.Version);

        // The cancel freed both devices, so a second goal can be made at once; it is past its departure later.
        var other = await CreateAsync();
        _time.SetUtcNow(Departure.AddMinutes(1));
        Assert.IsType<CancelOutcome.Conflict>(await service.CancelAsync(Owner, other.Goal.Goal.Id, Ct));
        Assert.Null((await new GoalStore(_database).GetAsync(Owner, other.Goal.Goal.Id, Ct))!.CancelledAt);
    }

    private GoalPlanningService Service() => new(
        new BeforeCancelGoalStore(new GoalStore(_database), () => Interlocked.Exchange(ref _beforeFirstCancelWrite, null)),
        new PlanStore(_database),
        new PriceStore(_database),
        new DeviceReader(_database),
        new CommandStore(_database),
        Options.Create(new PlannerOptions()),
        Options.Create(new PricesOptions { Zone = _zone }),
        _time,
        NullLogger<GoalPlanningService>.Instance);

    private async Task<GoalOutcome.Planned> CreateAsync() =>
        Assert.IsType<GoalOutcome.Planned>(await Service().CreateAsync(Owner, new GoalRequest(_vehicle, _charger, 80, Departure), Ct));

    // A confirmed v1 with its four commands in due order: start 18:15, stop 18:45, start 19:00, stop 19:15.
    private async Task<(GoalOutcome.Planned Planned, IReadOnlyList<StoredCommand> Commands)> ConfirmedAsync()
    {
        var planned = await CreateAsync();
        _time.Advance(TimeSpan.FromMinutes(2));
        var confirmed = Assert.IsType<ConfirmOutcome.Confirmed>(await Service().ConfirmAsync(Owner, planned.Plan.Plan.Id, Ct));
        Assert.Equal(4, confirmed.Commands.Count);
        return (planned, confirmed.Commands);
    }

    private async Task MoveAsync(StoredCommand command, Action<Command> move)
    {
        var loaded = (await Commands.FindAsync(command.Id, Ct))!;
        move(loaded.Command);
        Assert.NotNull(await Commands.SaveAsync(loaded, Ct));
    }

    private async Task<DeviceId> DeviceAsync(FakeTimeProvider clock, string provider, string externalId, DeviceType type, DeviceAttributes attributes)
    {
        clock.Advance(TimeSpan.FromMilliseconds(1));
        var device = new Device(DeviceId.New(clock), Owner, provider, externalId, type, Capabilities.ReadTelemetry, attributes);
        return await new DeviceStateStore(_database).EnsureAsync(device, TimeSpan.FromMinutes(1), clock.GetUtcNow(), Ct);
    }

    private Task<UpdateResult> ChargeAsync(double socPercent) =>
        _database.GetCollection<BsonDocument>(MongoIndexes.Devices).UpdateOneAsync(
            new BsonDocument("_id", _vehicle.Value),
            new BsonDocument("$set", new BsonDocument("lastReading", new BsonDocument
            {
                { "ts", Evening.AddMinutes(-5).UtcDateTime },
                { "energyWh", 0L },
                { "powerW", 0 },
                { "socPercent", socPercent },
            })),
            cancellationToken: Ct);

    private Task<PriceWriteResult> PricesAsync(DateTimeOffset from, DateTimeOffset to, decimal price)
    {
        var slots = new List<PriceSlot>();
        for (var s = from; s < to; s = s.AddMinutes(15))
        {
            slots.Add(new PriceSlot(_zone, s, price));
        }

        return new PriceStore(_database).UpsertAsync(slots, Evening, Ct);
    }

    // The real store, with a hook that runs once just before a cancel writes: another writer acting between the
    // service's read and its transaction.
    private sealed class BeforeCancelGoalStore(IGoalStore inner, Func<Func<Task>?> takeHook) : IGoalStore
    {
        public async Task<GoalWriteOutcome> CancelAsync(StoredPlan cancelled, StoredGoal goal, StoredPlan? running, IReadOnlyCollection<CommandId> expectedCancelledStarts, CommandBatch stopBatch, DateTimeOffset now, CancellationToken cancellationToken)
        {
            if (takeHook() is { } hook)
            {
                await hook();
            }

            return await inner.CancelAsync(cancelled, goal, running, expectedCancelledStarts, stopBatch, now, cancellationToken);
        }

        public Task<GoalWriteOutcome> CreateAsync(StoredGoal goal, StoredPlan firstVersion, DateTimeOffset now, CancellationToken cancellationToken) =>
            inner.CreateAsync(goal, firstVersion, now, cancellationToken);

        public Task<GoalWriteOutcome> ChangeAsync(StoredGoal goal, StoredPlan nextVersion, CancellationToken cancellationToken) =>
            inner.ChangeAsync(goal, nextVersion, cancellationToken);

        public Task<GoalWriteOutcome> AddChangeDraftAsync(StoredPlan draft, CancellationToken cancellationToken) =>
            inner.AddChangeDraftAsync(draft, cancellationToken);

        public Task<GoalWriteOutcome> ConfirmAsync(StoredPlan draft, StoredPlan? running, StoredGoal? changedGoal, CommandBatch commands, DateTimeOffset now, CancellationToken cancellationToken) =>
            inner.ConfirmAsync(draft, running, changedGoal, commands, now, cancellationToken);

        public Task<GoalWriteOutcome> ReplanConfirmedAsync(StoredPlan nextVersion, StoredPlan running, CommandBatch commands, DateTimeOffset now, CancellationToken cancellationToken) =>
            inner.ReplanConfirmedAsync(nextVersion, running, commands, now, cancellationToken);

        public Task<StoredGoal?> GetAsync(OwnerId ownerId, GoalId goalId, CancellationToken cancellationToken) =>
            inner.GetAsync(ownerId, goalId, cancellationToken);

        public Task<IReadOnlyList<StoredGoal>> ListAsync(OwnerId ownerId, GoalId? before, int take, CancellationToken cancellationToken) =>
            inner.ListAsync(ownerId, before, take, cancellationToken);

        public Task<IReadOnlyList<StoredGoal>> ListOpenAsync(DateTimeOffset departingAfter, CancellationToken cancellationToken) =>
            inner.ListOpenAsync(departingAfter, cancellationToken);

        public Task<IReadOnlyList<StoredGoal>> ListDepartingAsync(OwnerId ownerId, DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken cancellationToken) =>
            inner.ListDepartingAsync(ownerId, fromUtc, toUtc, cancellationToken);
    }
}
