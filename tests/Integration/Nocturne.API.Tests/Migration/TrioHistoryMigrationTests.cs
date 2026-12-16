using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Services.Migration;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Migration;

[Collection(ApiIntegrationShards.Four)]
[Trait("Category", "Integration")]
[Trait("Compatibility", "TrioSync")]
public class TrioHistoryMigrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private readonly DateTimeOffset _at = DateTimeOffset.UtcNow.AddDays(-45);
    private readonly string[] _readings = Enumerable.Range(0, 45)
        .Select(_ => Guid.NewGuid().ToString().ToUpperInvariant()).ToArray();
    private readonly string _meal = Guid.NewGuid().ToString().ToUpperInvariant();

    [Fact]
    public async Task Replaying_Api_and_Mongo_imports_preserves_separate_Trio_histories()
    {
        await using var source = new NightscoutContainer();
        await source.StartAsync();
        await SeedAsync(source.Client, 45, 110, 'a');
        var api = new StartMigrationRequest
        {
            Mode = MigrationMode.Api, NightscoutUrl = source.BaseUrl, NightscoutApiSecret = NightscoutContainer.ApiSecret,
            Collections = ["entries", "treatments", "devicestatus", "profile"],
        };
        await ImportAsync(AuthenticatedClient, api);
        await CheckAsync(AuthenticatedClient, 45, 110, 'a');
        await ImportAsync(AuthenticatedClient, api);

        // Reuse the timestamps and client ids for a different tenant.
        await source.CleanupDataAsync();
        await SeedAsync(source.Client, 90, 120, 'b');
        var slug = $"history-{Guid.NewGuid():N}"[..20];
        var tenantId = await AuthTestHelpers.SeedTenantAsync(Fixture, slug, "Other history");
        var tenant = new TenantContext(tenantId, slug, "Other history", true, IsDemo: false);
        await using var conn = await OpenPostgresAsync();
        var (_, token) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, tenantId, "History owner");
        using var other = AuthTestHelpers.CreateTenantBearerClient(Fixture, slug, AuthTestHelpers.GetBaseDomain(ApiClient), token);
        var mongo = new StartMigrationRequest
        {
            Mode = MigrationMode.MongoDb, MongoConnectionString = source.MongoConnectionString,
            MongoDatabaseName = "nightscout", Collections = api.Collections,
        };
        await ImportAsync(other, mongo, tenant);
        await CheckAsync(other, 90, 120, 'b');
        await ImportAsync(other, mongo, tenant);
        await CheckAsync(other, 90, 120, 'b');
        await CheckAsync(AuthenticatedClient, 45, 110, 'a');
    }

    private async Task SeedAsync(HttpClient source, int duration, int sgv, char token)
    {
        var at = IsoTimestamp.Format(_at);
        var entries = _readings.Select((id, day) => new
        {
            id, type = "sgv", sgv = sgv + day, device = "Trio",
            date = _at.AddDays(day).ToUnixTimeMilliseconds(), dateString = IsoTimestamp.Format(_at.AddDays(day)),
        });
        (await source.PostAsJsonAsync("/api/v1/entries.json", entries)).EnsureSuccessStatusCode();
        object[] treatments =
        [
            new { eventType = "Exercise", enteredBy = "Trio", created_at = at, duration, notes = "Walk" },
            new { eventType = "Carb Correction", enteredBy = "Trio", created_at = at, id = _meal, carbs = 12, fat = 3, protein = 4 },
            new { eventType = "Announcement", enteredBy = "Trio", created_at = at, notes = "Alarm", duration = 30 },
        ];
        (await source.PostAsJsonAsync("/api/v1/treatments.json", treatments)).EnsureSuccessStatusCode();
        var status = new { device = "Trio", created_at = at, openaps = new { recommendedBolus = 0.5, iob = new { iob = 1.25, time = at } } };
        (await source.PostAsJsonAsync("/api/v1/devicestatus.json", status)).EnsureSuccessStatusCode();
        var profile = TrioProfileFixture.Registration(_at, token, false, "Walk", 90);
        (await source.PostAsJsonAsync("/api/v1/profile.json", profile)).EnsureSuccessStatusCode();
    }

    private async Task ImportAsync(
        HttpClient client, StartMigrationRequest request, TenantContext? tenant = null)
    {
        var start = await client.PostAsJsonAsync("/api/v4/migration/start", request);
        start.EnsureSuccessStatusCode();
        var job = (await start.Content.ReadFromJsonAsync<MigrationJobInfo>())!;
        await MigrationJobPump.RunAsync(Fixture, tenant);
        var status = (await client.GetFromJsonAsync<MigrationJobStatus>($"/api/v4/migration/{job.Id}/status"))!;
        status.State.Should().Be(MigrationJobState.Completed);
        foreach (var collection in request.Collections)
        {
            var progress = status.CollectionProgress[collection];
            progress.IsComplete.Should().BeTrue(collection);
            progress.DocumentsFailed.Should().Be(0, collection);
            progress.FailureReason.Should().BeNull(collection);
        }
    }

    private async Task CheckAsync(HttpClient client, int duration, int sgv, char token)
    {
        var from = IsoTimestamp.Format(_at.AddMinutes(-1));
        var to = IsoTimestamp.Format(_at.AddMinutes(1));
        var range = $"?find[created_at][$gte]={from}&find[created_at][$lte]={to}";
        var entries = await client.GetFromJsonAsync<JsonArray>(
            $"/api/v1/entries.json?count={_readings.Length + 1}&find[date][$gte]={_at.ToUnixTimeMilliseconds()}");
        entries.Should().HaveCount(_readings.Length);
        var byTime = entries!.ToDictionary(e => e!["date"]!.GetValue<long>(), e => e!);
        for (var day = 0; day < _readings.Length; day++)
        {
            var entry = byTime[_at.AddDays(day).ToUnixTimeMilliseconds()];
            entry["sgv"]!.GetValue<int>().Should().Be(sgv + day);
            entry["id"]!.GetValue<string>().Should().Be(_readings[day]);
        }

        var rows = await client.GetFromJsonAsync<JsonArray>("/api/v1/treatments.json" + range);
        var treatments = rows!.ToDictionary(t => t!["eventType"]!.GetValue<string>(), t => t!);
        treatments.Keys.Should().BeEquivalentTo("Exercise", "Carb Correction", "Announcement");
        treatments["Exercise"]["duration"]!.GetValue<double>().Should().Be(duration);
        treatments["Exercise"]["notes"]!.GetValue<string>().Should().Be("Walk");
        treatments["Announcement"]["duration"]!.GetValue<double>().Should().Be(30);
        var meal = treatments["Carb Correction"];
        meal["id"]!.GetValue<string>().Should().Be(_meal);
        meal["fat"]!.GetValue<double>().Should().Be(3);
        meal["protein"]!.GetValue<double>().Should().Be(4);
        var statuses = await client.GetFromJsonAsync<JsonArray>("/api/v1/devicestatus.json" + range);
        statuses!.Single()!["openaps"]!["recommendedBolus"]!.GetValue<double>().Should().Be(0.5);
        var profiles = await client.GetFromJsonAsync<JsonArray>($"/api/v1/profiles.json?find[startDate][$lte]={to}");
        var profile = profiles!.Single()!;
        profile["store"]!["default"]!["delay"]!.GetValue<int>().Should().Be(0);
        profile["deviceToken"]!.GetValue<string>().Should().Be(new string(token, 64));
    }
}
