using CheapHours.Persistence.Commands;
using CheapHours.Persistence.Goals;
using CheapHours.Persistence.Plans;

namespace CheapHours.Host.Goals;

/// <summary>What cancelling a goal gave; the API maps each case to one status code.</summary>
internal abstract record CancelOutcome
{
    private CancelOutcome()
    {
    }

    /// <summary>The goal is cancelled and its plan ended (202).</summary>
    /// <param name="Goal">The goal, with its cancel time.</param>
    /// <param name="Plan">The plan's new <c>Cancelled</c> version.</param>
    /// <param name="Commands">The commands the cancel created: one stop when charging may be under way, otherwise none.</param>
    public sealed record Cancelled(StoredGoal Goal, StoredPlan Plan, IReadOnlyList<StoredCommand> Commands) : CancelOutcome;

    /// <summary>The goal does not exist for this owner (404).</summary>
    public sealed record NotFound : CancelOutcome;

    /// <summary>The goal is already cancelled, its departure has passed, or the plan kept moving while cancelling (409).</summary>
    /// <param name="Detail">What conflicts, for the problem's detail.</param>
    public sealed record Conflict(string Detail) : CancelOutcome;
}
