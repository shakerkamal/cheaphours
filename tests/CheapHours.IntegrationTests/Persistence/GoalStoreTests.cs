using CheapHours.Core.Commands;
using CheapHours.Core.Goals;
using CheapHours.Core.Ids;
using CheapHours.IntegrationTests.Infrastructure;
using CheapHours.Persistence;
using CheapHours.Persistence.Commands;
using CheapHours.Persistence.Goals;
using CheapHours.Persistence.Plans;
using CheapHours.Planning;
using MongoDB.Bson;
using static CheapHours.IntegrationTests.Persistence.GoalPlanSamples;

namespace CheapHours.IntegrationTests.Persistence;

/// <summary>
/// Goals, device claims and their transactional writes (charging-goals spec, design §3). The tests share one
/// database and keep apart by a per-test suffix on every goal and device id.
/// </summary>
public sealed class GoalStoreTests(MongoFixture mongo) : IAsyncLifetime
{
    private readonly string _s = SharedDatabases.NewSuffix();
    private IMongoDatabase _database = null!;

    private GoalStore Goals => new(_database);

    private PlanStore Plans => new(_database);

    private IMongoCollection<BsonDocument> Claims => _database.GetCollection<BsonDocument>(MongoIndexes.GoalClaims);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _database = await SharedDatabases.GetAsync(mongo, nameof(GoalStoreTests));

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task Creating_a_goal_stores_it_with_plan_version_one()
    {
        var goal = NewGoal("a", "car", "box", Now.AddHours(13));

        Assert.Equal(GoalWriteOutcome.Stored, await Goals.CreateAsync(goal, Version(goal, 1), Now, Ct));

        Assert.Equal(goal, await Goals.GetAsync(Owner, goal.Goal.Id, Ct));
        var plan = await Plans.GetCurrentAsync(goal.Goal.Id, Ct);
        Assert.Equal(1, plan!.Plan.Version);
        Assert.Equal($"plan_a{_s}:v1", plan.VersionId);
        Assert.Equal(PlanStatus.Draft, plan.Plan.Status);
        Assert.Equal(Now.AddMinutes(10), plan.Plan.ExpiresAtUtc);
        Assert.Equal(PlanReason.Created, plan.Reason);
        Assert.Equal(Version(goal, 1).Plan.Slots, plan.Plan.Slots);
    }

    [Fact]
    public async Task Second_goal_for_a_claimed_vehicle_is_refused_and_writes_nothing()
    {
        var first = NewGoal("a", "car", "box", Now.AddHours(13));
        await Goals.CreateAsync(first, Version(first, 1), Now, Ct);
        var second = NewGoal("b", "car", "box2", Now.AddHours(20));

        Assert.Equal(GoalWriteOutcome.DeviceBusy, await Goals.CreateAsync(second, Version(second, 1), Now, Ct));

        Assert.Null(await Goals.GetAsync(Owner, second.Goal.Id, Ct));
        Assert.Null(await Plans.GetCurrentAsync(second.Goal.Id, Ct));
        Assert.Null(await Claims.Find(new BsonDocument("_id", $"dev_box2{_s}")).FirstOrDefaultAsync(Ct));
        Assert.Equal($"goal_a{_s}", (await Claims.Find(new BsonDocument("_id", $"dev_car{_s}")).SingleAsync(Ct))["goalId"].AsString);
    }

    [Fact]
    public async Task Second_goal_for_a_claimed_charger_is_refused()
    {
        var first = NewGoal("a", "car", "box", Now.AddHours(13));
        await Goals.CreateAsync(first, Version(first, 1), Now, Ct);
        var second = NewGoal("b", "car2", "box", Now.AddHours(20));

        Assert.Equal(GoalWriteOutcome.DeviceBusy, await Goals.CreateAsync(second, Version(second, 1), Now, Ct));
    }

    [Fact]
    public async Task Claim_is_free_again_after_departure()
    {
        var first = NewGoal("a", "car", "box", Now.AddHours(1));
        await Goals.CreateAsync(first, Version(first, 1), Now, Ct);
        var later = Now.AddHours(2);
        var second = NewGoal("b", "car", "box", later.AddHours(12));

        Assert.Equal(GoalWriteOutcome.Stored, await Goals.CreateAsync(second, Version(second, 1, madeAt: later), later, Ct));

        Assert.Equal($"goal_b{_s}", (await Claims.Find(new BsonDocument("_id", $"dev_car{_s}")).SingleAsync(Ct))["goalId"].AsString);
    }

    [Fact]
    public async Task Concurrent_goals_for_one_vehicle_store_exactly_one()
    {
        var goals = Enumerable.Range(0, 4).Select(i => NewGoal($"c{i}", "car", $"box{i}", Now.AddHours(13))).ToList();

        var outcomes = await Task.WhenAll(goals.Select(g => Goals.CreateAsync(g, Version(g, 1), Now, Ct)));

        Assert.Single(outcomes, o => o == GoalWriteOutcome.Stored);
        var ids = new BsonArray(goals.Select(g => g.Goal.Id.Value));
        Assert.Equal(1, await _database.GetCollection<BsonDocument>(MongoIndexes.Goals).CountDocumentsAsync(new BsonDocument("_id", new BsonDocument("$in", ids)), cancellationToken: Ct));
    }

    [Fact]
    public async Task Changing_a_goal_stores_it_with_a_new_version_and_moves_the_claims()
    {
        var goal = NewGoal("a", "car", "box", Now.AddHours(13));
        await Goals.CreateAsync(goal, Version(goal, 1), Now, Ct);
        var changedAt = Now.AddMinutes(5);
        var changed = goal with { Goal = new Goal(goal.Goal.Id, Owner, goal.Goal.VehicleDeviceId, goal.Goal.ChargerDeviceId, 90, Now.AddHours(15)), UpdatedAt = changedAt };

        Assert.Equal(GoalWriteOutcome.Stored, await Goals.ChangeAsync(changed, Version(changed, 2, madeAt: changedAt, reason: PlanReason.GoalChanged), Ct));

        var stored = await Goals.GetAsync(Owner, goal.Goal.Id, Ct);
        Assert.Equal(90, stored!.Goal.TargetSocPercent);
        Assert.Equal(Now.AddHours(15), stored.Goal.DepartureUtc);
        Assert.Equal(changedAt, stored.UpdatedAt);
        var versions = await Plans.ListVersionsAsync(goal.Goal.Id, Ct);
        Assert.Equal([PlanStatus.Superseded, PlanStatus.Draft], versions.Select(v => v.Plan.Status));
        Assert.Equal(PlanReason.GoalChanged, versions[1].Reason);
        var claims = await Claims.Find(new BsonDocument("goalId", goal.Goal.Id.Value)).ToListAsync(Ct);
        Assert.Equal(2, claims.Count);
        Assert.All(claims, c => Assert.Equal(Now.AddHours(15).UtcDateTime, c["until"].ToUniversalTime()));
    }

    [Fact]
    public async Task Change_racing_another_version_writes_nothing()
    {
        var goal = NewGoal("a", "car", "box", Now.AddHours(13));
        await Goals.CreateAsync(goal, Version(goal, 1), Now, Ct);
        Assert.True(await Plans.AddVersionAsync(Version(goal, 2, reason: PlanReason.PricesPublished), Ct));
        var changed = goal with { Goal = new Goal(goal.Goal.Id, Owner, goal.Goal.VehicleDeviceId, goal.Goal.ChargerDeviceId, 90, goal.Goal.DepartureUtc) };

        Assert.Equal(GoalWriteOutcome.VersionTaken, await Goals.ChangeAsync(changed, Version(changed, 2, reason: PlanReason.GoalChanged), Ct));

        Assert.Equal(80, (await Goals.GetAsync(Owner, goal.Goal.Id, Ct))!.Goal.TargetSocPercent);
    }

    [Fact]
    public async Task Another_owners_goal_is_not_found()
    {
        var goal = NewGoal("a", "car", "box", Now.AddHours(13));
        await Goals.CreateAsync(goal, Version(goal, 1), Now, Ct);

        Assert.Null(await Goals.GetAsync(OwnerId.Parse("own_other"), goal.Goal.Id, Ct));
    }

    [Fact]
    public async Task Open_and_departing_lists_filter_by_departure()
    {
        var soon = NewGoal("a", "car", "box", Now.AddHours(2));
        var later = NewGoal("b", "car2", "box2", Now.AddHours(20));
        var other = NewGoal("c", "car3", "box3", Now.AddHours(5), OwnerId.Parse("own_other"));
        foreach (var g in new[] { soon, later, other })
        {
            await Goals.CreateAsync(g, Version(g, 1), Now, Ct);
        }

        Assert.Equal([$"goal_a{_s}", $"goal_c{_s}", $"goal_b{_s}"], Mine(await Goals.ListOpenAsync(Now, Ct)));
        Assert.Equal([$"goal_b{_s}"], Mine(await Goals.ListOpenAsync(Now.AddHours(10), Ct)));
        Assert.Equal([$"goal_a{_s}"], Mine(await Goals.ListDepartingAsync(Owner, Now, Now.AddHours(10), Ct)));
    }

    [Fact]
    public async Task Confirming_a_draft_stores_it_confirmed_with_its_commands_and_announcements()
    {
        var goal = NewGoal("cf", "car", "box", Now.AddHours(13));
        var draft = Version(goal, 1);
        await Goals.CreateAsync(goal, draft, Now, Ct);
        var batch = CommandSamples.ForPlan(draft, goal.Goal.ChargerDeviceId, Now);

        Assert.Equal(GoalWriteOutcome.Stored, await Goals.ConfirmAsync(draft, null, null, batch, Now.AddMinutes(2), Ct));

        var plan = await Plans.GetCurrentAsync(goal.Goal.Id, Ct);
        Assert.Equal((PlanStatus.Confirmed, Now.AddMinutes(2)), (plan!.Plan.Status, plan.ConfirmedAt!.Value));
        var commands = await new CommandStore(_database).ListForPlanVersionAsync(goal.PlanId, 1, Ct);
        Assert.Equal(4, commands.Count);
        Assert.All(commands, c => Assert.Equal(CommandState.Pending, c.Command.State));
        Assert.Equal(4, await Outbox.CountDocumentsAsync(Builders<BsonDocument>.Filter.In("commandId", commands.Select(c => c.Id.Value)), cancellationToken: Ct));
    }

    [Fact]
    public async Task Confirming_twice_or_below_a_newer_version_writes_nothing()
    {
        var goal = NewGoal("c2", "car", "box", Now.AddHours(13));
        var draft = Version(goal, 1);
        await Goals.CreateAsync(goal, draft, Now, Ct);
        await Goals.ConfirmAsync(draft, null, null, CommandBatch.None, Now, Ct);

        var again = CommandSamples.ForPlan(draft, goal.Goal.ChargerDeviceId, Now);
        Assert.Equal(GoalWriteOutcome.PlanChanged, await Goals.ConfirmAsync(draft, null, null, again, Now, Ct));

        var other = NewGoal("c3", "car2", "box2", Now.AddHours(13));
        await Goals.CreateAsync(other, Version(other, 1), Now, Ct);
        await Plans.AddVersionAsync(Version(other, 2, reason: PlanReason.PricesPublished), Ct);
        Assert.Equal(GoalWriteOutcome.PlanChanged, await Goals.ConfirmAsync(Version(other, 1), null, null, CommandBatch.None, Now, Ct));

        Assert.Empty(await new CommandStore(_database).ListForPlanVersionAsync(goal.PlanId, 1, Ct));
        Assert.Equal(PlanStatus.Draft, (await Plans.GetCurrentAsync(other.Goal.Id, Ct))!.Plan.Status);
    }

    [Fact]
    public async Task Change_draft_keeps_the_running_version_and_supersedes_an_earlier_draft()
    {
        var (goal, running) = await ConfirmedAsync("cd");
        await Goals.AddChangeDraftAsync(Version(goal, 2) with { ProposedTargetSocPercent = 85 }, Ct);

        Assert.Equal(GoalWriteOutcome.Stored, await Goals.AddChangeDraftAsync(Version(goal, 3) with { ProposedTargetSocPercent = 90 }, Ct));

        var versions = await Plans.ListVersionsAsync(goal.Goal.Id, Ct);
        Assert.Equal([PlanStatus.Confirmed, PlanStatus.Superseded, PlanStatus.Draft], versions.Select(v => v.Plan.Status));
        Assert.Equal(running.Plan.Version, (await Plans.GetRunningAsync(goal.Goal.Id, Ct))!.Plan.Version);
        Assert.Equal(80, (await Goals.GetAsync(Owner, goal.Goal.Id, Ct))!.Goal.TargetSocPercent);
    }

    [Fact]
    public async Task Confirming_a_change_draft_applies_its_values_and_supersedes_the_running_version()
    {
        var (goal, running) = await ConfirmedAsync("ca");
        var later = goal.Goal.DepartureUtc.AddHours(2);
        var draft = Version(goal, 2) with { ProposedTargetSocPercent = 90, ProposedDepartureAt = later };
        await Goals.AddChangeDraftAsync(draft, Ct);
        var changed = goal with { Goal = new Goal(goal.Goal.Id, Owner, goal.Goal.VehicleDeviceId, goal.Goal.ChargerDeviceId, 90, later), UpdatedAt = Now.AddMinutes(5) };

        Assert.Equal(GoalWriteOutcome.Stored, await Goals.ConfirmAsync(draft, running, changed, CommandBatch.None, Now.AddMinutes(5), Ct));

        var stored = await Goals.GetAsync(Owner, goal.Goal.Id, Ct);
        Assert.Equal((90, later), (stored!.Goal.TargetSocPercent, stored.Goal.DepartureUtc));
        var claim = await Claims.Find(new BsonDocument("_id", goal.Goal.ChargerDeviceId.Value)).SingleAsync(Ct);
        Assert.Equal(later.UtcDateTime, claim["until"].ToUniversalTime());
        Assert.Equal([PlanStatus.Superseded, PlanStatus.Confirmed], (await Plans.ListVersionsAsync(goal.Goal.Id, Ct)).Select(v => v.Plan.Status));
    }

    [Fact]
    public async Task Re_planning_a_confirmed_plan_supersedes_the_running_version_and_a_change_draft()
    {
        var (goal, running) = await ConfirmedAsync("rp");
        await Goals.AddChangeDraftAsync(Version(goal, 2) with { ProposedTargetSocPercent = 90 }, Ct);
        var next = Version(goal, 3, PlanStatus.Confirmed, confirmedAt: running.ConfirmedAt, reason: PlanReason.PricesPublished);

        Assert.Equal(GoalWriteOutcome.Stored, await Goals.ReplanConfirmedAsync(next, running, CommandBatch.None, Now.AddMinutes(5), Ct));

        Assert.Equal([PlanStatus.Superseded, PlanStatus.Superseded, PlanStatus.Confirmed], (await Plans.ListVersionsAsync(goal.Goal.Id, Ct)).Select(v => v.Plan.Status));
        Assert.Equal(3, (await Plans.GetRunningAsync(goal.Goal.Id, Ct))!.Plan.Version);
    }

    [Fact]
    public async Task Re_planning_a_version_that_is_no_longer_running_writes_nothing()
    {
        var (goal, running) = await ConfirmedAsync("rs");
        await Goals.ReplanConfirmedAsync(Version(goal, 2, PlanStatus.Confirmed, reason: PlanReason.PricesPublished), running, CommandBatch.None, Now, Ct);

        var stale = Version(goal, 3, PlanStatus.Confirmed, reason: PlanReason.ChargeDrift);
        Assert.Equal(GoalWriteOutcome.PlanChanged, await Goals.ReplanConfirmedAsync(stale, running, CommandBatch.None, Now, Ct));
        Assert.Equal(GoalWriteOutcome.VersionTaken, await Goals.ReplanConfirmedAsync(Version(goal, 2, PlanStatus.Confirmed), running, CommandBatch.None, Now, Ct));

        Assert.Equal(2, (await Plans.GetCurrentAsync(goal.Goal.Id, Ct))!.Plan.Version);
    }

    [Fact]
    public async Task Goal_stored_without_a_cancel_time_reads_as_open()
    {
        var goal = NewGoal("nc", "car", "box", Now.AddHours(13));
        await Goals.CreateAsync(goal, Version(goal, 1), Now, Ct);

        var document = await _database.GetCollection<BsonDocument>(MongoIndexes.Goals).Find(new BsonDocument("_id", goal.Goal.Id.Value)).SingleAsync(Ct);
        Assert.False(document.Contains("cancelledAt"));
        var stored = await Goals.GetAsync(Owner, goal.Goal.Id, Ct);
        Assert.Null(stored!.CancelledAt);
        Assert.True(stored.IsOpenAt(Now));
    }

    [Fact]
    public async Task Cancelled_goal_is_left_out_of_the_open_and_departing_lists()
    {
        var cancelled = NewGoal("x1", "car", "box", Now.AddHours(2));
        var open = NewGoal("x2", "car2", "box2", Now.AddHours(3));
        foreach (var g in new[] { cancelled, open })
        {
            await Goals.CreateAsync(g, Version(g, 1), Now, Ct);
        }

        Assert.Equal(GoalWriteOutcome.Stored, await CancelAsync(cancelled, 2, running: null, Now.AddMinutes(5)));

        Assert.Equal([$"goal_x2{_s}"], Mine(await Goals.ListOpenAsync(Now, Ct)));
        Assert.Equal([$"goal_x2{_s}"], Mine(await Goals.ListDepartingAsync(Owner, Now, Now.AddHours(10), Ct)));
        var stored = await Goals.GetAsync(Owner, cancelled.Goal.Id, Ct);
        Assert.Equal(Now.AddMinutes(5), stored!.CancelledAt);
        Assert.False(stored.IsOpenAt(Now.AddMinutes(5)));
    }

    // charging-goals: "Goal with a draft only".
    [Fact]
    public async Task Cancelling_a_draft_only_goal_supersedes_the_draft_and_stores_no_command()
    {
        var goal = NewGoal("cx", "car", "box", Now.AddHours(13));
        await Goals.CreateAsync(goal, Version(goal, 1), Now, Ct);
        var at = Now.AddMinutes(3);

        Assert.Equal(GoalWriteOutcome.Stored, await CancelAsync(goal, 2, running: null, at));

        var versions = await Plans.ListVersionsAsync(goal.Goal.Id, Ct);
        Assert.Equal([PlanStatus.Superseded, PlanStatus.Cancelled], versions.Select(v => v.Plan.Status));
        Assert.Equal(PlanReason.Cancelled, versions[1].Reason);
        Assert.Empty(versions[1].Plan.Slots);
        Assert.Null(versions[1].Plan.ExpiresAtUtc);
        Assert.Empty(await new CommandStore(_database).ListForPlanAsync(goal.PlanId, Ct));
        var stored = await Goals.GetAsync(Owner, goal.Goal.Id, Ct);
        Assert.Equal((at, at), (stored!.CancelledAt!.Value, stored.UpdatedAt));
    }

    // charging-goals: "Confirmed plan with a change draft above it".
    [Fact]
    public async Task Cancelling_a_confirmed_plan_supersedes_it_and_its_change_draft_and_keeps_the_goals_values()
    {
        var (goal, running) = await ConfirmedAsync("cc");
        await Goals.AddChangeDraftAsync(Version(goal, 2) with { ProposedTargetSocPercent = 90 }, Ct);

        Assert.Equal(GoalWriteOutcome.Stored, await CancelAsync(goal, 3, running, Now.AddMinutes(5)));

        Assert.Equal([PlanStatus.Superseded, PlanStatus.Superseded, PlanStatus.Cancelled], (await Plans.ListVersionsAsync(goal.Goal.Id, Ct)).Select(v => v.Plan.Status));
        Assert.Null(await Plans.GetRunningAsync(goal.Goal.Id, Ct));
        var stored = await Goals.GetAsync(Owner, goal.Goal.Id, Ct);
        Assert.Equal((80, goal.Goal.DepartureUtc), (stored!.Goal.TargetSocPercent, stored.Goal.DepartureUtc));
    }

    // charging-goals: "Start still pending".
    [Fact]
    public async Task Cancelling_withdraws_the_running_versions_unsent_commands_with_the_reason()
    {
        var goal = NewGoal("cp", "car", "box", Now.AddHours(13));
        var draft = Version(goal, 1);
        await Goals.CreateAsync(goal, draft, Now, Ct);
        var batch = CommandSamples.ForPlan(draft, goal.Goal.ChargerDeviceId, Now);
        await Goals.ConfirmAsync(draft, null, null, batch, Now, Ct);
        var running = (await Plans.GetRunningAsync(goal.Goal.Id, Ct))!;
        var starts = batch.Commands.Where(c => c.Command.Request.Type == CommandType.StartCharging).Select(c => c.Id).ToArray();

        Assert.Equal(GoalWriteOutcome.Stored, await CancelAsync(goal, 2, running, Now.AddMinutes(5), starts));

        var commands = await new CommandStore(_database).ListForPlanAsync(goal.PlanId, Ct);
        Assert.Equal(4, commands.Count);
        Assert.All(commands, c => Assert.Equal(CommandState.Cancelled, c.Command.State));
        Assert.All(commands, c => Assert.Equal($"Cancelled by {goal.PlanId}:v2", c.Command.History[^1].Reason));
        Assert.Equal(0, await Outbox.CountDocumentsAsync(Builders<BsonDocument>.Filter.In("commandId", commands.Select(c => c.Id.Value)), cancellationToken: Ct));
    }

    [Fact]
    public async Task Cancelling_stores_the_stop_with_its_announcement()
    {
        var (goal, running) = await ConfirmedAsync("cs");
        var at = Now.AddMinutes(20);
        var cancelled = CancelledVersion(goal, 2, at);
        var stop = StopFor(goal, cancelled, at);

        Assert.Equal(GoalWriteOutcome.Stored, await Goals.CancelAsync(cancelled, goal with { CancelledAt = at, UpdatedAt = at }, running, [], stop, at, Ct));

        var stored = Assert.Single(await new CommandStore(_database).ListForPlanVersionAsync(goal.PlanId, 2, Ct));
        Assert.Equal((CommandType.StopCharging, CommandState.Pending, at), (stored.Command.Request.Type, stored.Command.State, stored.Command.DueAt));
        Assert.Equal($"{goal.PlanId}:v2:slot_2026-11-03T18:15Z:StopCharging", stored.Command.IdempotencyKey);
        Assert.Equal(1, await Outbox.CountDocumentsAsync(new BsonDocument("commandId", stored.Id.Value), cancellationToken: Ct));
    }

    // charging-goals: "After cancellation".
    [Fact]
    public async Task Cancelling_frees_the_vehicle_and_the_charger_at_once()
    {
        var goal = NewGoal("cf1", "car", "box", Now.AddHours(13));
        await Goals.CreateAsync(goal, Version(goal, 1), Now, Ct);
        var at = Now.AddMinutes(5);
        await CancelAsync(goal, 2, running: null, at);
        var next = NewGoal("cf2", "car", "box", Now.AddHours(14));

        Assert.Equal(GoalWriteOutcome.Stored, await Goals.CreateAsync(next, Version(next, 1, madeAt: at), at, Ct));

        Assert.Equal($"goal_cf2{_s}", (await Claims.Find(new BsonDocument("_id", $"dev_box{_s}")).SingleAsync(Ct))["goalId"].AsString);
    }

    [Fact]
    public async Task Cancel_below_a_newer_version_writes_nothing()
    {
        var goal = NewGoal("cv", "car", "box", Now.AddHours(13));
        await Goals.CreateAsync(goal, Version(goal, 1), Now, Ct);
        Assert.True(await Plans.AddVersionAsync(Version(goal, 2, reason: PlanReason.PricesPublished), Ct));

        Assert.Equal(GoalWriteOutcome.PlanChanged, await CancelAsync(goal, 2, running: null, Now.AddMinutes(5)));

        await AssertUntouchedAsync(goal, [PlanStatus.Superseded, PlanStatus.Draft]);
    }

    [Fact]
    public async Task Cancel_of_a_draft_confirmed_meanwhile_writes_nothing()
    {
        var goal = NewGoal("cm", "car", "box", Now.AddHours(13));
        var draft = Version(goal, 1);
        await Goals.CreateAsync(goal, draft, Now, Ct);
        await Goals.ConfirmAsync(draft, null, null, CommandBatch.None, Now.AddMinutes(1), Ct);

        // Read before the confirmation: no running version.
        Assert.Equal(GoalWriteOutcome.PlanChanged, await CancelAsync(goal, 2, running: null, Now.AddMinutes(2)));

        await AssertUntouchedAsync(goal, [PlanStatus.Confirmed]);
    }

    // charging-goals: "Start being handed to the charger", read before the claim.
    [Fact]
    public async Task Cancel_that_expected_a_start_a_dispatcher_claimed_meanwhile_writes_nothing()
    {
        var goal = NewGoal("cl", "car", "box", Now.AddHours(13));
        var draft = Version(goal, 1);
        await Goals.CreateAsync(goal, draft, Now, Ct);
        var batch = CommandSamples.ForPlan(draft, goal.Goal.ChargerDeviceId, Now);
        await Goals.ConfirmAsync(draft, null, null, batch, Now, Ct);
        var running = (await Plans.GetRunningAsync(goal.Goal.Id, Ct))!;
        var commands = new CommandStore(_database);
        var start = batch.Commands[0];
        var loaded = (await commands.FindAsync(start.Id, Ct))!;
        loaded.Command.Publish(start.Command.DueAt);
        await commands.SaveAsync(loaded, Ct);
        Assert.NotNull(await commands.TryClaimAsync(start.Id, "worker-0", start.Command.DueAt, TimeSpan.FromSeconds(45), Ct));

        Assert.Equal(GoalWriteOutcome.PlanChanged, await CancelAsync(goal, 2, running, start.Command.DueAt.AddSeconds(1), [start.Id]));

        await AssertUntouchedAsync(goal, [PlanStatus.Confirmed]);
        Assert.Equal(CommandState.Published, (await commands.FindAsync(start.Id, Ct))!.Command.State);
        foreach (var other in batch.Commands.Skip(1))
        {
            Assert.Equal(CommandState.Pending, (await commands.FindAsync(other.Id, Ct))!.Command.State);
        }
    }

    // charging-goals: "Write fails part-way".
    [Fact]
    public async Task Cancel_that_fails_part_way_leaves_the_goal_its_plan_and_its_commands_unchanged()
    {
        var goal = NewGoal("cw", "car", "box", Now.AddHours(13));
        var draft = Version(goal, 1);
        await Goals.CreateAsync(goal, draft, Now, Ct);
        var batch = CommandSamples.ForPlan(draft, goal.Goal.ChargerDeviceId, Now);
        await Goals.ConfirmAsync(draft, null, null, batch, Now, Ct);
        var running = (await Plans.GetRunningAsync(goal.Goal.Id, Ct))!;
        var at = Now.AddMinutes(20);
        var cancelled = CancelledVersion(goal, 2, at);
        var stop = StopFor(goal, cancelled, at);
        var commands = new CommandStore(_database);

        // A command elsewhere already holds the stop's key, so the last insert fails after the goal was marked.
        var squatter = new StoredCommand(
            Command.Create(new DeviceCommand(CommandId.Parse($"cmd_squat{_s}"), goal.Goal.ChargerDeviceId, CommandType.StopCharging, stop.Commands[0].Command.IdempotencyKey), Now),
            Owner,
            null);
        await commands.CreateWithOutboxAsync(squatter, CommandSamples.Announcement(squatter), Ct);

        await Assert.ThrowsAnyAsync<MongoException>(() => Goals.CancelAsync(cancelled, goal with { CancelledAt = at, UpdatedAt = at }, running, [], stop, at, Ct));

        await AssertUntouchedAsync(goal, [PlanStatus.Confirmed]);
        Assert.All(await commands.ListForPlanAsync(goal.PlanId, Ct), c => Assert.Equal(CommandState.Pending, c.Command.State));
        Assert.Equal(4, await Outbox.CountDocumentsAsync(Builders<BsonDocument>.Filter.In("commandId", batch.Commands.Select(c => c.Id.Value)), cancellationToken: Ct));
        Assert.Null(await commands.FindAsync(stop.Commands[0].Id, Ct));
    }

    private IMongoCollection<BsonDocument> Outbox => _database.GetCollection<BsonDocument>(MongoIndexes.Outbox);

    private static StoredPlan CancelledVersion(StoredGoal goal, int version, DateTimeOffset at) => new(
        new Plan(goal.PlanId, goal.Goal.Id, goal.Goal.OwnerId, version, PlanStatus.Cancelled, [], 0m, 0m, targetMissed: false, pricesComplete: true, at),
        PlanReason.Cancelled,
        40.5m,
        goal.Goal.TargetSocPercent,
        0);

    private static CommandBatch StopFor(StoredGoal goal, StoredPlan cancelled, DateTimeOffset at)
    {
        var s = PlanCancellation.Stop(cancelled.Plan, at);
        var stop = new StoredCommand(
            Command.Create(new DeviceCommand(CommandId.Parse($"cmd_{Guid.NewGuid():N}"), goal.Goal.ChargerDeviceId, s.Type, s.IdempotencyKey), at, s.DueAt),
            goal.Goal.OwnerId,
            null,
            cancelled.Plan.Id,
            cancelled.Plan.Version);
        return new CommandBatch([stop], [CommandSamples.Announcement(stop, createdAt: at)]);
    }

    private Task<GoalWriteOutcome> CancelAsync(StoredGoal goal, int version, StoredPlan? running, DateTimeOffset at, IReadOnlyCollection<CommandId>? expectedStarts = null) =>
        Goals.CancelAsync(CancelledVersion(goal, version, at), goal with { CancelledAt = at, UpdatedAt = at }, running, expectedStarts ?? [], CommandBatch.None, at, Ct);

    // Nothing of a refused or failed cancel is left: the goal is open, its versions and its claims are as before.
    private async Task AssertUntouchedAsync(StoredGoal goal, PlanStatus[] versions)
    {
        var stored = await Goals.GetAsync(Owner, goal.Goal.Id, Ct);
        Assert.Null(stored!.CancelledAt);
        Assert.Equal(versions, (await Plans.ListVersionsAsync(goal.Goal.Id, Ct)).Select(v => v.Plan.Status));
        var claims = await Claims.Find(new BsonDocument("goalId", goal.Goal.Id.Value)).ToListAsync(Ct);
        Assert.Equal(2, claims.Count);
        Assert.All(claims, c => Assert.Equal(goal.Goal.DepartureUtc.UtcDateTime, c["until"].ToUniversalTime()));
    }

    private async Task<(StoredGoal Goal, StoredPlan Running)> ConfirmedAsync(string name)
    {
        var goal = NewGoal(name, "car", "box", Now.AddHours(13));
        var draft = Version(goal, 1);
        await Goals.CreateAsync(goal, draft, Now, Ct);
        Assert.Equal(GoalWriteOutcome.Stored, await Goals.ConfirmAsync(draft, null, null, CommandBatch.None, Now, Ct));
        return (goal, (await Plans.GetRunningAsync(goal.Goal.Id, Ct))!);
    }

    // Only this test's goals: the database is shared with the other tests of the class.
    private IEnumerable<string> Mine(IEnumerable<StoredGoal> goals) =>
        goals.Select(g => g.Goal.Id.Value).Where(id => id.EndsWith(_s, StringComparison.Ordinal));

    private StoredGoal NewGoal(string name, string vehicle, string charger, DateTimeOffset departure, OwnerId? owner = null) =>
        Goal($"goal_{name}{_s}", $"dev_{vehicle}{_s}", $"dev_{charger}{_s}", departure, owner);
}
