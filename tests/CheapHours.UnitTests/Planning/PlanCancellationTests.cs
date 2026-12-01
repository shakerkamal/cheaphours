using CheapHours.Core.Commands;
using CheapHours.Core.Goals;
using CheapHours.Core.Ids;
using CheapHours.Planning;

namespace CheapHours.UnitTests.Planning;

/// <summary>Whether cancelling a goal sends a stop, and the stop it sends (charging-goals spec).</summary>
public sealed class PlanCancellationTests
{
    private static readonly DateTimeOffset Day = new(2026, 11, 8, 0, 0, 0, TimeSpan.Zero);
    private static readonly PlanId PlanId = PlanId.Parse("plan_8812");
    private static readonly DeviceId Charger = DeviceId.Parse("dev_wallbox_01");
    private static readonly IReadOnlySet<CommandId> NonePredicted = new HashSet<CommandId>();

    // "Start still pending": both commands are withdrawn, so nothing runs.
    [Fact]
    public void Pending_start_withdrawn_by_the_cancel_is_not_charging()
    {
        var start = Start(At(3, 0));
        var stop = Stop(At(4, 0));

        Assert.False(PlanCancellation.MayBeCharging([start, stop], Ids(start, stop)));
    }

    // "Charging in the current slot".
    [Fact]
    public void Confirmed_start_with_its_stop_withdrawn_is_charging()
    {
        var start = Start(At(1, 0), CommandState.Confirmed);
        var stop = Stop(At(2, 0));

        Assert.True(PlanCancellation.MayBeCharging([start, stop], Ids(stop)));
    }

    // "Start sent but not yet confirmed".
    [Theory]
    [InlineData(CommandState.Sent)]
    [InlineData(CommandState.Reconciling)]
    public void Start_handed_to_the_charger_is_charging(CommandState state)
    {
        var start = Start(At(1, 0), state);

        Assert.True(PlanCancellation.MayBeCharging([start, Stop(At(2, 0))], NonePredicted));
    }

    // "Start being handed to the charger": a claimed Published start is not predicted cancelled.
    [Fact]
    public void Published_start_that_the_cancel_leaves_is_charging()
    {
        var start = Start(At(1, 0), CommandState.Published);
        var stop = Stop(At(2, 0));

        Assert.True(PlanCancellation.MayBeCharging([start, stop], Ids(stop)));
    }

    // A stop to an idle charger costs less than guessing wrong.
    [Theory]
    [InlineData(CommandState.Rejected)]
    [InlineData(CommandState.DeadLettered)]
    public void Failed_start_still_counts_as_charging(CommandState state)
    {
        Assert.True(PlanCancellation.MayBeCharging([Start(At(1, 0), state)], NonePredicted));
    }

    // "Charging already finished".
    [Fact]
    public void Confirmed_stop_after_the_start_ends_the_charging()
    {
        var commands = new[] { Start(At(1, 0), CommandState.Confirmed), Stop(At(1, 30), CommandState.Confirmed) };

        Assert.False(PlanCancellation.MayBeCharging(commands, NonePredicted));
    }

    [Fact]
    public void A_stop_that_is_not_confirmed_does_not_end_the_charging()
    {
        var commands = new[] { Start(At(1, 0), CommandState.Confirmed), Stop(At(1, 30), CommandState.Sent) };

        Assert.True(PlanCancellation.MayBeCharging(commands, NonePredicted));
    }

    [Fact]
    public void Cancelled_start_is_not_charging()
    {
        Assert.False(PlanCancellation.MayBeCharging([Start(At(1, 0), CommandState.Cancelled)], NonePredicted));
    }

    // A re-plan that continued the run made no start of its own: v1's start and cancelled stop, v2's pending stop.
    [Fact]
    public void Run_continued_by_a_re_plan_is_charging()
    {
        var v1Start = Start(At(1, 0), CommandState.Confirmed);
        var v1Stop = Stop(At(1, 30), CommandState.Cancelled);
        var v2Stop = Stop(At(2, 0));

        Assert.True(PlanCancellation.MayBeCharging([v2Stop, v1Stop, v1Start], Ids(v2Stop)));
    }

    [Fact]
    public void Commands_are_walked_in_due_order()
    {
        var commands = new[] { Start(At(3, 0), CommandState.Confirmed), Stop(At(1, 30), CommandState.Confirmed), Start(At(1, 0), CommandState.Confirmed) };

        Assert.True(PlanCancellation.MayBeCharging(commands, NonePredicted));
    }

    [Fact]
    public void No_commands_is_not_charging()
    {
        Assert.False(PlanCancellation.MayBeCharging([], NonePredicted));
    }

    // "Charging in the current slot": cancelled at 01:20 into version 2.
    [Fact]
    public void Stop_is_due_now_and_keyed_by_the_cancelled_version_and_the_current_slot()
    {
        var stop = PlanCancellation.Stop(Cancelled(2), At(1, 20));

        Assert.Equal(CommandType.StopCharging, stop.Type);
        Assert.Equal(At(1, 20), stop.DueAt);
        Assert.Equal(At(1, 15), stop.KeySlot.StartUtc);
        Assert.Equal("plan_8812:v2:slot_2026-11-08T01:15Z:StopCharging", stop.IdempotencyKey);
    }

    [Fact]
    public void Stop_needs_a_cancelled_version_and_utc()
    {
        var confirmed = new Plan(PlanId, GoalId.Parse("goal_1"), OwnerId.Parse("own_demo"), 1, PlanStatus.Confirmed, [], 0, 0, false, true, Day);

        Assert.Throws<ArgumentException>(() => PlanCancellation.Stop(confirmed, At(1, 20)));
        Assert.Throws<ArgumentException>(() => PlanCancellation.Stop(Cancelled(2), new DateTimeOffset(2026, 11, 8, 2, 20, 0, TimeSpan.FromHours(1))));
    }

    private static DateTimeOffset At(int hour, int minute) => Day.AddHours(hour).AddMinutes(minute);

    private static HashSet<CommandId> Ids(params Command[] commands) => [.. commands.Select(c => c.Id)];

    private static Command Start(DateTimeOffset dueAt, CommandState state = CommandState.Pending) => Make(CommandType.StartCharging, dueAt, state);

    private static Command Stop(DateTimeOffset dueAt, CommandState state = CommandState.Pending) => Make(CommandType.StopCharging, dueAt, state);

    // Drives a new command through the transition table to the wanted state.
    private static Command Make(CommandType type, DateTimeOffset dueAt, CommandState state)
    {
        var command = Command.Create(new DeviceCommand(CommandId.Parse("cmd_" + Guid.NewGuid().ToString("N")), Charger, type, $"key-{Guid.NewGuid():N}"), Day, dueAt);
        var at = dueAt;
        switch (state)
        {
            case CommandState.Pending:
                break;
            case CommandState.Cancelled:
                command.Cancel(at, "Superseded by plan_8812:v2");
                break;
            case CommandState.Published:
                command.Publish(at);
                break;
            case CommandState.DeadLettered:
                command.Publish(at);
                command.GiveUp(at, "attempts exhausted");
                break;
            default:
                command.Publish(at);
                command.Accept(at);
                if (state == CommandState.Confirmed)
                {
                    command.Confirm(at);
                }
                else if (state == CommandState.Reconciling)
                {
                    command.TimeOut(at);
                }
                else if (state == CommandState.Rejected)
                {
                    command.Reject(at, "refused");
                }

                break;
        }

        Assert.Equal(state, command.State);
        return command;
    }

    private static Plan Cancelled(int version) =>
        new(PlanId, GoalId.Parse("goal_1"), OwnerId.Parse("own_demo"), version, PlanStatus.Cancelled, [], 0, 0, false, true, Day);
}
