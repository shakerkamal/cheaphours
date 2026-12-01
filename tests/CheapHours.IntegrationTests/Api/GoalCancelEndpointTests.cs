using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CheapHours.Core;
using CheapHours.Core.Commands;
using CheapHours.Core.Goals;
using CheapHours.Core.Ids;
using CheapHours.Persistence.Commands;
using CheapHours.Persistence.Goals;
using CheapHours.Persistence.Plans;

namespace CheapHours.IntegrationTests.Api;

/// <summary>
/// <c>POST /v1/goals/{id}/cancel</c> against the API role on real MongoDB (planning-api spec: cancelling a goal returns
/// its cancelled plan; goals that cannot be cancelled are refused; a repeated cancel returns the first response;
/// public-api: cancel needs execute). Each test seeds its own goal, so the tests share one host and database.
/// </summary>
public sealed class GoalCancelEndpointTests(SharedApi shared) : IClassFixture<SharedApi>
{
    private static readonly OwnerId OwnerA = OwnerId.Parse("own_a");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private PlanStore Plans => new(shared.Database);

    private CommandStore Commands => new(shared.Database);

    // planning-api: "Charging under way".
    [Fact]
    public async Task Goal_charging_now_gets_202_with_its_cancelled_plan_and_one_pending_stop()
    {
        var (goal, planId) = await ChargingAsync();
        using var client = shared.Api.CreateClient(ApiFactory.ExecuteKeyA);

        using var response = await CancelAsync(client, goal, Guid.NewGuid().ToString());

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal($"/v1/goals/{goal}/plan", response.Headers.Location!.OriginalString);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(JsonValueKind.String, body.GetProperty("goal").GetProperty("cancelledAt").ValueKind);
        var plan = body.GetProperty("plan");
        Assert.Equal(("Cancelled", 2, 0), (plan.GetProperty("status").GetString(), plan.GetProperty("version").GetInt32(), plan.GetProperty("slots").GetArrayLength()));
        Assert.Equal(JsonValueKind.Null, plan.GetProperty("expiresAt").ValueKind);
        var command = Assert.Single(body.GetProperty("commands").EnumerateArray());
        Assert.Equal("Pending", command.GetProperty("state").GetString());
        var stop = await Commands.FindAsync(CommandId.Parse(command.GetProperty("id").GetString()!), Ct);
        Assert.Equal((CommandType.StopCharging, planId, 2), (stop!.Command.Request.Type, stop.PlanId!.Value, stop.PlanVersion!.Value));
    }

    // planning-api: "Draft only".
    [Fact]
    public async Task Goal_with_a_draft_gets_202_with_no_commands()
    {
        var goal = await PlanSeeds.GoalAsync(shared.Database, OwnerA, Departure(), 1m, 2m);
        using var client = shared.Api.CreateClient(ApiFactory.ExecuteKeyA);

        using var response = await CancelAsync(client, goal, Guid.NewGuid().ToString());

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("Cancelled", body.GetProperty("plan").GetProperty("status").GetString());
        Assert.Equal(0, body.GetProperty("commands").GetArrayLength());
    }

    // planning-api: "Plan read after the cancel".
    [Fact]
    public async Task Plan_read_after_the_cancel_is_the_cancelled_version()
    {
        var goal = await PlanSeeds.GoalAsync(shared.Database, OwnerA, Departure(), 1m, 2m);
        using var client = shared.Api.CreateClient(ApiFactory.ExecuteKeyA);
        using var cancelled = await CancelAsync(client, goal, Guid.NewGuid().ToString());
        var version = (await cancelled.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("plan").GetProperty("version").GetInt32();

        var plan = await client.GetFromJsonAsync<JsonElement>(new Uri($"/v1/goals/{goal}/plan", UriKind.Relative), Ct);

        Assert.Equal(("Cancelled", version), (plan.GetProperty("status").GetString(), plan.GetProperty("version").GetInt32()));
    }

    // public-api: "Cancel needs execute".
    [Fact]
    public async Task Read_key_gets_403_and_nothing_changes()
    {
        var goal = await PlanSeeds.GoalAsync(shared.Database, OwnerA, Departure(), 1m, 2m);
        using var client = shared.Api.CreateClient(ApiFactory.ReadKeyA);

        using var response = await CancelAsync(client, goal, Guid.NewGuid().ToString());

        await AssertProblemAsync(response, HttpStatusCode.Forbidden, "forbidden");
        await AssertUncancelledAsync(goal, OwnerA, versions: 1);
    }

    // planning-api: "Another owner's goal".
    [Fact]
    public async Task Another_owners_goal_gets_404_and_is_unchanged()
    {
        var owner = OwnerId.Parse("own_b");
        var goal = await PlanSeeds.GoalAsync(shared.Database, owner, Departure(), 1m, 2m);
        using var client = shared.Api.CreateClient(ApiFactory.ExecuteKeyA);

        using var response = await CancelAsync(client, goal, Guid.NewGuid().ToString());

        await AssertProblemAsync(response, HttpStatusCode.NotFound, "not-found");
        await AssertUncancelledAsync(goal, owner, versions: 1);
    }

    // planning-api: "Cancelled twice with different keys".
    [Fact]
    public async Task Second_cancel_with_a_new_key_gets_409_and_adds_nothing()
    {
        var (goal, planId) = await ChargingAsync();
        using var client = shared.Api.CreateClient(ApiFactory.ExecuteKeyA);
        using var first = await CancelAsync(client, goal, Guid.NewGuid().ToString());

        using var second = await CancelAsync(client, goal, Guid.NewGuid().ToString());

        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        await AssertProblemAsync(second, HttpStatusCode.Conflict, "conflict");
        Assert.Equal(2, (await Plans.ListVersionsAsync(goal, Ct)).Count);
        Assert.Single(await Commands.ListForPlanVersionAsync(planId, 2, Ct));
    }

    // planning-api: "Goal in the past".
    [Fact]
    public async Task Goal_departed_yesterday_gets_409_and_shows_no_cancel_time()
    {
        var made = DateTimeOffset.UtcNow.AddDays(-2);
        var goal = await PlanSeeds.GoalAsync(shared.Database, OwnerA, SlotGrid.Floor(DateTimeOffset.UtcNow).AddDays(-1), 1m, 2m, madeAt: made);
        using var client = shared.Api.CreateClient(ApiFactory.ExecuteKeyA);

        using var response = await CancelAsync(client, goal, Guid.NewGuid().ToString());

        await AssertProblemAsync(response, HttpStatusCode.Conflict, "conflict");
        await AssertUncancelledAsync(goal, OwnerA, versions: 1);
    }

    // planning-api: "Client retries the cancel".
    [Fact]
    public async Task Same_key_twice_returns_the_first_response_with_the_same_version_and_stop()
    {
        var (goal, planId) = await ChargingAsync();
        using var client = shared.Api.CreateClient(ApiFactory.ExecuteKeyA);
        var key = Guid.NewGuid().ToString();

        using var first = await CancelAsync(client, goal, key);
        using var second = await CancelAsync(client, goal, key);

        Assert.Equal((HttpStatusCode.Accepted, HttpStatusCode.Accepted), (first.StatusCode, second.StatusCode));
        var a = await first.Content.ReadFromJsonAsync<JsonElement>(Ct);
        var b = await second.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(a.GetProperty("plan").GetProperty("version").GetInt32(), b.GetProperty("plan").GetProperty("version").GetInt32());
        Assert.Equal(StopId(a), StopId(b));
        Assert.Single(await Commands.ListForPlanVersionAsync(planId, 2, Ct));
    }

    private static DateTimeOffset Departure() => SlotGrid.Floor(DateTimeOffset.UtcNow).AddHours(13);

    private static string StopId(JsonElement body) => Assert.Single(body.GetProperty("commands").EnumerateArray()).GetProperty("id").GetString()!;

    private static async Task<HttpResponseMessage> CancelAsync(HttpClient client, GoalId goal, string idempotencyKey)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/v1/goals/{goal}/cancel", UriKind.Relative));
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        return await client.SendAsync(request, Ct);
    }

    private static async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string type)
    {
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == status, $"Expected {status}, got {response.StatusCode}: {body}");
        Assert.EndsWith("/" + type, JsonDocument.Parse(body).RootElement.GetProperty("type").GetString(), StringComparison.Ordinal);
    }

    // A goal confirmed through the API whose run starts in the current slot, with the start confirmed by the charger.
    private async Task<(GoalId Goal, PlanId Plan)> ChargingAsync()
    {
        var goal = await PlanSeeds.GoalAsync(shared.Database, OwnerA, Departure(), 1m, 2m, slotStarts: [SlotGrid.Floor(DateTimeOffset.UtcNow)]);
        var planId = (await Plans.GetCurrentAsync(goal, Ct))!.Plan.Id;
        using var client = shared.Api.CreateClient(ApiFactory.ExecuteKeyA);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/v1/plans/{planId}/confirm", UriKind.Relative));
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        using var confirmed = await client.SendAsync(request, Ct);
        Assert.Equal(HttpStatusCode.Accepted, confirmed.StatusCode);

        var start = (await Commands.ListForPlanVersionAsync(planId, 1, Ct)).Single(c => c.Command.Request.Type == CommandType.StartCharging);
        var now = DateTimeOffset.UtcNow;
        start.Command.Publish(now);
        start.Command.Accept(now.AddMilliseconds(1));
        start.Command.Confirm(now.AddMilliseconds(2));
        Assert.NotNull(await Commands.SaveAsync(start, Ct));
        return (goal, planId);
    }

    private async Task AssertUncancelledAsync(GoalId goal, OwnerId owner, int versions)
    {
        Assert.Null((await new GoalStore(shared.Database).GetAsync(owner, goal, Ct))!.CancelledAt);
        var stored = await Plans.ListVersionsAsync(goal, Ct);
        Assert.Equal(versions, stored.Count);
        Assert.DoesNotContain(stored, v => v.Plan.Status == PlanStatus.Cancelled);
    }
}
