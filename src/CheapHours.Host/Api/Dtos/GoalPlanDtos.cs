using CheapHours.Core.Goals;
using CheapHours.Core.Ids;

namespace CheapHours.Host.Api.Dtos;

/// <summary>The body of <c>POST /v1/goals</c>.</summary>
/// <param name="VehicleDeviceId">The vehicle to charge.</param>
/// <param name="ChargerDeviceId">The charger to command.</param>
/// <param name="TargetSocPercent">The target state of charge, 1–100.</param>
/// <param name="DepartureAt">When the car must be ready (UTC).</param>
internal sealed record CreateGoalRequest(DeviceId VehicleDeviceId, DeviceId ChargerDeviceId, int TargetSocPercent, DateTimeOffset DepartureAt);

/// <summary>A charging goal.</summary>
/// <param name="Id">The goal id.</param>
/// <param name="VehicleDeviceId">The vehicle to charge.</param>
/// <param name="ChargerDeviceId">The charger to command.</param>
/// <param name="TargetSocPercent">The target state of charge.</param>
/// <param name="DepartureAt">When the car must be ready (UTC).</param>
/// <param name="CancelledAt">When the goal was cancelled (UTC), or null while it was not.</param>
internal sealed record GoalDto(GoalId Id, DeviceId VehicleDeviceId, DeviceId ChargerDeviceId, int TargetSocPercent, DateTimeOffset DepartureAt, DateTimeOffset? CancelledAt);

/// <summary>One goal in <c>GET /v1/goals</c>, with its current plan's status.</summary>
/// <param name="Id">The goal id.</param>
/// <param name="VehicleDeviceId">The vehicle to charge.</param>
/// <param name="ChargerDeviceId">The charger to command.</param>
/// <param name="TargetSocPercent">The target state of charge.</param>
/// <param name="DepartureAt">When the car must be ready (UTC).</param>
/// <param name="CancelledAt">When the goal was cancelled (UTC), or null while it was not.</param>
/// <param name="CurrentPlan">The goal's current plan version; read it in full at <c>/v1/goals/{id}/plan</c>.</param>
internal sealed record GoalSummaryDto(GoalId Id, DeviceId VehicleDeviceId, DeviceId ChargerDeviceId, int TargetSocPercent, DateTimeOffset DepartureAt, DateTimeOffset? CancelledAt, PlanSummaryDto CurrentPlan);

/// <summary>A goal's current plan version, as listed with the goal.</summary>
/// <param name="Id">The plan id.</param>
/// <param name="Version">The current version.</param>
/// <param name="Status">Draft, confirmed, superseded, expired or cancelled; the same status <c>GET /v1/goals/{id}/plan</c> shows.</param>
/// <param name="ExpiresAt">When a draft expires (UTC); absent once confirmed.</param>
internal sealed record PlanSummaryDto(PlanId Id, int Version, PlanStatus Status, DateTimeOffset? ExpiresAt);

/// <summary>The response to <c>POST /v1/goals</c>: the goal and its first draft plan.</summary>
/// <param name="Goal">The created goal.</param>
/// <param name="Plan">Its draft plan; confirm it before it expires.</param>
internal sealed record GoalCreatedResponse(GoalDto Goal, PlanDto Plan);

/// <summary>A charging plan version.</summary>
/// <param name="Id">The plan id.</param>
/// <param name="GoalId">The goal it serves.</param>
/// <param name="Version">The plan version; re-planning creates a new one.</param>
/// <param name="Status">Draft, confirmed, superseded, expired or cancelled (the goal was cancelled; no slots, zero costs).</param>
/// <param name="Slots">The chosen 15-minute slots.</param>
/// <param name="ExpectedCostEur">The plan's expected cost in EUR (exchange price only).</param>
/// <param name="ArrivalCostEur">The cost of charging on arrival instead, in EUR.</param>
/// <param name="SavingsEur">The difference, in EUR.</param>
/// <param name="TargetMissed">Whether the available slots cannot reach the target before departure.</param>
/// <param name="PricesComplete">Whether every chosen slot and every slot of charging on arrival had a published price; when not, unpriced slots add nothing to either cost.</param>
/// <param name="ExpiresAt">When a draft expires (UTC); absent once confirmed.</param>
/// <param name="ProposedTargetSocPercent">The target a change draft proposes; confirming it applies it. Null on other versions.</param>
/// <param name="ProposedDepartureAt">The departure a change draft proposes (UTC); confirming it applies it. Null on other versions.</param>
internal sealed record PlanDto(
    PlanId Id,
    GoalId GoalId,
    int Version,
    PlanStatus Status,
    IReadOnlyList<PlanSlotDto> Slots,
    decimal ExpectedCostEur,
    decimal ArrivalCostEur,
    decimal SavingsEur,
    bool TargetMissed,
    bool PricesComplete,
    DateTimeOffset? ExpiresAt,
    int? ProposedTargetSocPercent = null,
    DateTimeOffset? ProposedDepartureAt = null);

/// <summary>The body of <c>PATCH /v1/goals/{id}</c>: the values to change; at least one is required.</summary>
/// <param name="TargetSocPercent">The new target state of charge, 1–100, or absent to keep it.</param>
/// <param name="DepartureAt">The new departure (UTC), or absent to keep it.</param>
internal sealed record UpdateGoalRequest(int? TargetSocPercent = null, DateTimeOffset? DepartureAt = null);

/// <summary>The response to <c>PATCH /v1/goals/{id}</c>: the changed goal and its new draft plan.</summary>
/// <param name="Goal">The goal with its new values.</param>
/// <param name="Plan">Its current plan; confirm it before it expires.</param>
internal sealed record GoalUpdatedResponse(GoalDto Goal, PlanDto Plan);

/// <summary>One slot of a plan.</summary>
/// <param name="Start">Slot start (UTC).</param>
/// <param name="End">Slot end (UTC).</param>
/// <param name="PowerW">Charging power during the slot in W.</param>
internal sealed record PlanSlotDto(DateTimeOffset Start, DateTimeOffset End, int PowerW);

/// <summary>The response to <c>POST /v1/plans/{id}/confirm</c>: the confirmed plan and the commands it created.</summary>
/// <param name="Plan">The confirmed plan.</param>
/// <param name="Commands">The created commands; follow each at <c>/v1/commands/{id}</c>.</param>
internal sealed record PlanConfirmedResponse(PlanDto Plan, IReadOnlyList<CommandAcceptedResponse> Commands);

/// <summary>The response to <c>POST /v1/goals/{id}/cancel</c>: the cancelled goal, its cancelled plan and the commands the cancel created.</summary>
/// <param name="Goal">The goal, showing when it was cancelled.</param>
/// <param name="Plan">The plan's new version, with status <c>Cancelled</c> and no slots.</param>
/// <param name="Commands">One stop when the plan may have charging under way, otherwise none; follow it at <c>/v1/commands/{id}</c>.</param>
internal sealed record GoalCancelledResponse(GoalDto Goal, PlanDto Plan, IReadOnlyList<CommandAcceptedResponse> Commands);
