using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The v4 write routes and a connector's publish tell the clients of the legacy <c>treatments</c> collection what reads
/// serve since, through the services as they are registered.
/// </summary>
[Collection(ApiIntegrationShards.One)]
[Trait("Category", "Integration")]
public class TreatmentRecordBroadcastIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Source = DataSources.GlookoConnector;

    private readonly DateTimeOffset _at = DateTimeOffset.UtcNow.AddMinutes(-30);

    private BroadcastLog Log => Fixture.Services.GetRequiredService<BroadcastLog>();

    [Fact]
    public async Task A_dose_created_edited_and_given_foods_through_v4_is_told_of_each_time()
    {
        Log.Clear();
        var bolus = await PostAsync("insulin/boluses", new { timestamp = _at, insulin = 2.5 });
        var carbs = await PostAsync("nutrition/carbs", new { timestamp = _at, carbs = 30 });

        Log.Served.Select(s => (s.Action, s.Treatment.RecordId)).Should().Equal(("create", bolus), ("create", carbs));

        Log.Clear();
        (await AuthenticatedClient.PutAsJsonAsync($"/api/v4/insulin/boluses/{bolus}", new { timestamp = _at, insulin = 3.5 }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        Told().Should().Be(("update", bolus));
        Log.Served.Single().Treatment.Insulin.Should().Be(3.5);

        Log.Clear();
        (await AuthenticatedClient.PostAsJsonAsync(
            $"/api/v4/nutrition/carbs/{carbs}/foods", new { portions = 1, carbs = 30, note = "soup" })).StatusCode.Should().Be(HttpStatusCode.OK);
        Told().Should().Be(("update", carbs));
    }

    [Fact]
    public async Task Carbs_that_an_edit_moves_into_a_meal_leave_their_document()
    {
        var bolus = await PostAsync("insulin/boluses", new { timestamp = _at, insulin = 2.5 });
        var carbs = await PostAsync("nutrition/carbs", new { timestamp = _at, carbs = 30 });
        var meal = await AuthenticatedClient.GetFromJsonAsync<JsonElement>($"/api/v4/insulin/boluses/{bolus}");
        Log.Clear();

        (await AuthenticatedClient.PutAsJsonAsync(
            $"/api/v4/nutrition/carbs/{carbs}",
            new { timestamp = _at, carbs = 30, correlationId = meal.GetProperty("correlationId").GetGuid() })).StatusCode.Should().Be(HttpStatusCode.OK);

        Log.Served.Select(s => (s.Action, s.Treatment.RecordId)).Should().Equal(("delete", carbs), ("update", bolus));
        Log.Served[1].Treatment.Carbs.Should().Be(30);
    }

    [Theory]
    [InlineData(WriteOrigin.Live)]
    [InlineData(WriteOrigin.Backfill)]
    public async Task A_connectors_publish_is_told_of_for_its_recent_doses(WriteOrigin origin)
    {
        var now = DateTime.UtcNow;
        Log.Clear();

        await PublishAsync(
            [Dose("recent", now.AddHours(-1), 2), Dose("old", now.AddDays(-30), 9)], origin);

        Log.Served.Select(s => (s.Action, s.Treatment.Insulin)).Should().Equal(("create", 2.0));
    }

    [Fact]
    public async Task The_deletes_a_mirror_follows_are_told_of_for_its_recent_doses()
    {
        var now = DateTime.UtcNow;
        await PublishAsync([Dose("followed", now.AddHours(-1), 2), Dose("followed-old", now.AddDays(-30), 9)], WriteOrigin.Live);
        Log.Clear();

        await InSyncAsync(async p => await p.Copied.DeleteAsync<Bolus>(Source, ["followed", "followed-old"]) == 2);

        Log.Served.Select(s => (s.Action, s.Treatment.Insulin)).Should().Equal(("delete", 2.0));
    }

    [Fact]
    public async Task The_temp_basals_a_reconcile_deletes_are_told_of()
    {
        var start = DateTimeOffset.FromUnixTimeMilliseconds(_at.AddHours(-3).ToUnixTimeMilliseconds()).UtcDateTime;
        List<TempBasal> Reported(string key) =>
            [.. Enumerable.Range(0, 3).Select(i => new TempBasal
            {
                StartTimestamp = start.AddMinutes(30 * i), EndTimestamp = start.AddMinutes(30 * (i + 1)), Rate = 1, DataSource = Source, LegacyId = $"{key}-{i}",
            })];
        await InSyncAsync(p => p.Treatments.PublishTempBasalsAsync(Reported("a"), Source, WriteOrigin.Live));
        Log.Clear();

        await InSyncAsync(p => p.Treatments.PublishTempBasalsAsync(Reported("b"), Source, WriteOrigin.Live));

        Log.Served.Select(s => s.Action).Should().BeEquivalentTo(["delete", "delete", "delete", "create", "create", "create"]);
    }

    private (string Action, Guid? Row) Told()
    {
        var told = Log.Served.Should().ContainSingle().Subject;
        return (told.Action, told.Treatment.RecordId);
    }

    [Theory]
    [InlineData(WriteOrigin.Live)]
    [InlineData(WriteOrigin.Backfill)]
    public async Task Probe_retry(WriteOrigin origin)
    {
        Treatment Sent() => new()
        {
            Id = "6a1f0000000000000000f001", EventType = "Carb Correction", Carbs = 30, FoodType = "soup", EnteredBy = "synthetic",
            Mills = _at.ToUnixTimeMilliseconds(), Created_at = _at.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
        };
        var ok = new List<bool>();
        async Task PublishAsync() => await InSyncAsync(async p => { ok.Add(await p.Treatments.PublishTreatmentsAsync([Sent()], DataSources.NightscoutConnector, origin)); return true; });
        await using (await RowRefusal.OfAsync(Fixture.MigratorConnectionString, "INSERT", "treatment_foods", "TRUE", "53300"))
            await PublishAsync();
        var first = string.Join(";", Log.Served.Select(s => $"{s.Action} {s.Treatment.FoodType}"));
        Log.Clear();
        await PublishAsync();
        var second = string.Join(";", Log.Served.Select(s => $"{s.Action} {s.Treatment.FoodType}"));
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        $"{string.Join(",", ok)} | {first} | {second} | lines {db.TreatmentFoods.Count()} carbs {db.CarbIntakes.Count()}".Should().Be("?");
    }

    private async Task<Guid> PostAsync(string route, object body)
    {
        var answer = await AuthenticatedClient.PostAsJsonAsync($"/api/v4/{route}", body);
        answer.StatusCode.Should().Be(HttpStatusCode.Created, await answer.Content.ReadAsStringAsync());
        return (await answer.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private static Bolus Dose(string id, DateTime at, double insulin) =>
        new() { Timestamp = at, Insulin = insulin, DataSource = Source, LegacyId = id };

    private Task PublishAsync(IReadOnlyList<Bolus> doses, WriteOrigin origin) =>
        InSyncAsync(p => p.Treatments.PublishBolusesAsync(doses, Source, origin));

    private async Task InSyncAsync(Func<IConnectorPublisher, Task<bool>> publish)
    {
        await using var scope = TenantJobScope.Open(
            Fixture.Services,
            new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false),
            "test:treatment-records");
        (await publish(scope.ServiceProvider.GetRequiredService<IConnectorPublisher>())).Should().BeTrue();
    }
}
