using CheapHours.Core;
using CheapHours.Core.Commands;
using CheapHours.Core.Goals;
using CheapHours.Core.Ids;

namespace CheapHours.Planning;

/// <summary>
/// What cancelling a goal sends to its charger (charging-goals spec: cancelling a goal stops charging under way).
/// A start that the cancel cannot withdraw, because it was handed or is being handed to the charger, may have
/// started charging; unless a stop was confirmed after it, the cancel sends one stop, due at once. A stop to an idle
/// charger is answered already-in-effect, so the rule errs towards sending one.
/// </summary>
public static class PlanCancellation
{
    /// <summary>
    /// Returns whether the plan may have charging under way once the cancel has withdrawn
    /// <paramref name="predictedCancelled"/>. The commands are walked in due order: a start that is neither
    /// already <see cref="CommandState.Cancelled"/> nor predicted cancelled marks charging as possible (a
    /// <see cref="CommandState.Rejected"/> or <see cref="CommandState.DeadLettered"/> start too), and a later
    /// <see cref="CommandState.Confirmed"/> stop clears it.
    /// </summary>
    /// <param name="commands">Every command of the plan, across all its versions (a re-plan that continued a run made no start of its own).</param>
    /// <param name="predictedCancelled">The commands the cancel will withdraw: the running version's unsent ones.</param>
    /// <returns><see langword="true"/> when the charger should be told to stop.</returns>
    public static bool MayBeCharging(IEnumerable<Command> commands, IReadOnlySet<CommandId> predictedCancelled)
    {
        ArgumentNullException.ThrowIfNull(commands);
        ArgumentNullException.ThrowIfNull(predictedCancelled);

        var charging = false;
        foreach (var command in commands.OrderBy(c => c.DueAt))
        {
            charging = (command.Request.Type, command.State) switch
            {
                (CommandType.StartCharging, CommandState.Cancelled) => charging,
                (CommandType.StartCharging, _) when predictedCancelled.Contains(command.Id) => charging,
                (CommandType.StartCharging, _) => true,
                (CommandType.StopCharging, CommandState.Confirmed) => false,
                _ => charging,
            };
        }

        return charging;
    }

    /// <summary>
    /// Builds the stop a cancel sends: one <see cref="CommandType.StopCharging"/> due at <paramref name="now"/>,
    /// keyed by the cancelled version and the current slot. No other command can hold that key: the version is new.
    /// </summary>
    /// <param name="cancelledPlan">The plan's new <see cref="PlanStatus.Cancelled"/> version.</param>
    /// <param name="now">The time of the cancel (UTC).</param>
    /// <returns>The stop.</returns>
    /// <exception cref="ArgumentException"><paramref name="cancelledPlan"/> is not cancelled, or <paramref name="now"/> is not UTC.</exception>
    public static ScheduledCommand Stop(Plan cancelledPlan, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(cancelledPlan);
        if (cancelledPlan.Status != PlanStatus.Cancelled)
        {
            throw new ArgumentException("Only a cancelled plan version sends the cancel's stop.", nameof(cancelledPlan));
        }

        // The slot under way; only its start matters for the key. Floor checks UTC.
        var current = new PlanSlot(SlotGrid.Floor(now), powerW: 1);
        return new ScheduledCommand(
            CommandType.StopCharging,
            now,
            current,
            PlannedCommandKey.For(cancelledPlan.Id, cancelledPlan.Version, current, CommandType.StopCharging));
    }
}
