using CheapHours.Core.Goals;
using CheapHours.Core.Ids;

namespace CheapHours.UnitTests.Core;

public sealed class GoalPlanTests
{
    private static readonly GoalId GoalId = GoalId.Parse("goal_1");
    private static readonly PlanId PlanId = PlanId.Parse("plan_8812");
    private static readonly OwnerId Owner = OwnerId.Parse("own_demo");
    private static readonly DeviceId Car = DeviceId.Parse("dev_car_01");
    private static readonly DeviceId Wallbox = DeviceId.Parse("dev_wallbox_01");
    private static readonly DateTimeOffset Departure = new(2026, 10, 12, 5, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset OneAm = new(2026, 10, 12, 1, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset MadeAt = new(2026, 10, 11, 18, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Goal_links_a_vehicle_and_a_charger()
    {
        var goal = new Goal(GoalId, Owner, Car, Wallbox, targetSocPercent: 80, Departure);

        Assert.Equal(Car, goal.VehicleDeviceId);
        Assert.Equal(Wallbox, goal.ChargerDeviceId);
        Assert.Equal(80, goal.TargetSocPercent);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(101)]
    public void Goal_target_out_of_range_is_refused(int target)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new Goal(GoalId, Owner, Car, Wallbox, target, Departure));
    }

    [Fact]
    public void Goal_with_the_same_device_twice_is_refused()
    {
        Assert.Throws<ArgumentException>(() => new Goal(GoalId, Owner, Wallbox, Wallbox, 80, Departure));
    }

    [Fact]
    public void Goal_departure_must_be_utc()
    {
        var local = new DateTimeOffset(2026, 10, 12, 7, 0, 0, TimeSpan.FromHours(2));

        Assert.Throws<ArgumentException>(() => new Goal(GoalId, Owner, Car, Wallbox, 80, local));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(15)]
    [InlineData(30)]
    [InlineData(45)]
    public void Slot_on_the_15_minute_grid_is_created(int minute)
    {
        var slot = new PlanSlot(OneAm.AddMinutes(minute), 7400);

        Assert.Equal(TimeSpan.FromMinutes(15), slot.EndUtc - slot.StartUtc);
    }

    [Theory]
    [InlineData(7, 0)]
    [InlineData(0, 30)]
    public void Slot_off_the_15_minute_grid_is_refused(int minute, int second)
    {
        Assert.Throws<ArgumentException>(() => new PlanSlot(OneAm.AddMinutes(minute).AddSeconds(second), 7400));
    }

    [Fact]
    public void Slot_needs_positive_power_and_utc()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PlanSlot(OneAm, 0));
        Assert.Throws<ArgumentException>(() => new PlanSlot(new DateTimeOffset(2026, 10, 12, 3, 0, 0, TimeSpan.FromHours(2)), 7400));
    }

    [Fact]
    public void Savings_are_derived_from_the_two_costs()
    {
        var plan = Draft([new PlanSlot(OneAm, 7400)], expectedCostEur: 1.20m, arrivalCostEur: 2.00m);

        Assert.Equal(0.80m, plan.SavingsEur);
    }

    [Fact]
    public void Draft_needs_an_expiry_and_other_statuses_drop_it()
    {
        Assert.Throws<ArgumentException>(() => new Plan(PlanId, GoalId, Owner, 1, PlanStatus.Draft, [], 0, 0, false, true, MadeAt));

        var confirmed = new Plan(PlanId, GoalId, Owner, 1, PlanStatus.Confirmed, [], 0, 0, false, true, MadeAt, OneAm);
        Assert.Null(confirmed.ExpiresAtUtc);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Draft_expiry_at_or_before_made_is_refused(int minutes)
    {
        Assert.Throws<ArgumentException>(() =>
            new Plan(PlanId, GoalId, Owner, 1, PlanStatus.Draft, [], 0, 0, false, true, MadeAt, MadeAt.AddMinutes(minutes)));
    }

    [Fact]
    public void Plan_made_at_must_be_utc()
    {
        var local = new DateTimeOffset(2026, 10, 11, 20, 0, 0, TimeSpan.FromHours(2));

        Assert.Throws<ArgumentException>(() =>
            new Plan(PlanId, GoalId, Owner, 1, PlanStatus.Confirmed, [], 0, 0, false, true, local));
    }

    [Fact]
    public void Plan_keeps_its_flags_and_made_at()
    {
        var plan = new Plan(PlanId, GoalId, Owner, 2, PlanStatus.Confirmed, [], 0, 0, targetMissed: true, pricesComplete: false, MadeAt);

        Assert.True(plan.TargetMissed);
        Assert.False(plan.PricesComplete);
        Assert.Equal(MadeAt, plan.MadeAtUtc);
    }

    [Fact]
    public void Draft_reads_as_expired_once_its_expiry_has_passed()
    {
        var plan = Draft([]);

        Assert.Equal(PlanStatus.Draft, plan.StatusAsOf(MadeAt.AddMinutes(9).AddSeconds(59)));
        Assert.Equal(PlanStatus.Expired, plan.StatusAsOf(MadeAt.AddMinutes(10).AddSeconds(1)));
    }

    [Fact]
    public void Confirmed_plan_never_reads_as_expired()
    {
        var plan = new Plan(PlanId, GoalId, Owner, 1, PlanStatus.Confirmed, [], 0, 0, false, true, MadeAt);

        Assert.Equal(PlanStatus.Confirmed, plan.StatusAsOf(MadeAt.AddDays(3)));
    }

    // domain-model: "A cancelled plan has nothing to run".
    [Fact]
    public void Cancelled_plan_with_a_slot_or_an_expiry_is_refused()
    {
        Assert.Throws<ArgumentException>(() =>
            new Plan(PlanId, GoalId, Owner, 2, PlanStatus.Cancelled, [new PlanSlot(OneAm, 7400)], 0, 0, false, true, MadeAt));
        Assert.Throws<ArgumentException>(() =>
            new Plan(PlanId, GoalId, Owner, 2, PlanStatus.Cancelled, [], 0, 0, false, true, MadeAt, MadeAt.AddMinutes(10)));
    }

    [Fact]
    public void Cancelled_plan_keeps_its_status_whenever_it_is_read()
    {
        var plan = new Plan(PlanId, GoalId, Owner, 2, PlanStatus.Cancelled, [], 0, 0, false, true, MadeAt);

        Assert.Empty(plan.Slots);
        Assert.Null(plan.ExpiresAtUtc);
        Assert.Equal(PlanStatus.Cancelled, plan.StatusAsOf(MadeAt));
        Assert.Equal(PlanStatus.Cancelled, plan.StatusAsOf(MadeAt.AddDays(3)));
    }

    [Fact]
    public void Plan_version_starts_at_one()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new Plan(PlanId, GoalId, Owner, 0, PlanStatus.Confirmed, [], 0, 0, false, true, MadeAt));
    }

    [Fact]
    public void Overlapping_or_unordered_slots_are_refused()
    {
        Assert.Throws<ArgumentException>(() => Draft([new PlanSlot(OneAm.AddMinutes(15), 7400), new PlanSlot(OneAm, 7400)]));
        Assert.Throws<ArgumentException>(() => Draft([new PlanSlot(OneAm, 7400), new PlanSlot(OneAm, 3700)]));
    }

    [Fact]
    public void Non_adjacent_ascending_slots_are_allowed()
    {
        var plan = Draft([new PlanSlot(OneAm, 7400), new PlanSlot(OneAm.AddHours(2), 7400)]);

        Assert.Equal(2, plan.Slots.Count);
    }

    [Fact]
    public void Plan_copies_its_slots()
    {
        List<PlanSlot> slots = [new PlanSlot(OneAm, 7400)];
        var plan = Draft(slots);

        slots.Add(new PlanSlot(OneAm.AddHours(1), 7400));

        Assert.Single(plan.Slots);
    }

    private static Plan Draft(IReadOnlyList<PlanSlot> slots, decimal expectedCostEur = 1m, decimal arrivalCostEur = 2m) =>
        new(PlanId, GoalId, Owner, 1, PlanStatus.Draft, slots, expectedCostEur, arrivalCostEur, false, true, MadeAt, MadeAt.AddMinutes(10));
}
