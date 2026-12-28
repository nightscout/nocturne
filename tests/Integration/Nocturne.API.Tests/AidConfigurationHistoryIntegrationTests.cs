using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.AidConfigurations;
using Nocturne.API.Services.Jobs;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The configurations AAPS uploads, in a device status (3.4) or its settings document (4.0), read back as a history,
/// and the job that fills it from what is stored.
/// </summary>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public class AidConfigurationHistoryIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Route = "/api/v4/profile/aid-configurations";

    private readonly DateTimeOffset _now = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    [Fact]
    public async Task An_update_from_AAPS_3_4_to_4_0_reads_back_as_one_history_and_both_uploads_as_sent()
    {
        await PostStatusAsync(-5, Configuration("3.4.0"));
        await PostStatusAsync(-4, Configuration("3.4.0"));
        await PostStatusAsync(-3, new JsonObject());
        await PutDocumentAsync(-2, "Dana-i", clients: 1);
        await PutDocumentAsync(-1, "Dana-i", clients: 2);

        var history = await ReadAsync(AuthenticatedClient, -24);

        history["configurations"]!.AsArray().Select(c => (
                (string?)c!["version"], (string?)c["aps"], (string?)c["insulin"], (string?)c["source"],
                Hour(c["mills"]), Hour(c["lastSeenMills"]), Hour(c["endMills"])))
            .Should().Equal(
                ("3.4.0", "OpenAPSSMBPlugin", "InsulinLyumjevPlugin", "DeviceStatus", -5, -4, -2),
                ("4.0.0", "OpenAPSSMBPlugin", null, "SettingsDocument", -2, -1, null));
        history["configurations"]![0]!["settings"]!.ToJsonString().Should().Be("""{"openapsmb_max_iob":7.5}""");
        history["unknown"]!.AsArray().Select(u => (Hour(u!["from"]), Hour(u["to"]))).Should().Equal((-24, -5));

        var document = await AuthenticatedClient.GetFromJsonAsync<JsonObject>("/api/v3/settings/aaps");
        ((string?)document!["result"]!["signed"]).Should().Be(Signed(-1, "Dana-i", 2));
        var statuses = await AuthenticatedClient.GetFromJsonAsync<JsonArray>("/api/v1/devicestatus.json?count=10");
        statuses!.Count(s => JsonNode.DeepEquals(s!["configuration"], Configuration("3.4.0"))).Should().Be(2);
    }

    [Fact]
    public async Task A_comparison_says_what_differs_between_two_windows()
    {
        await PostStatusAsync(-50, Configuration("3.4.0"));
        await PostStatusAsync(-5, Configuration("3.4.1"));

        var answer = await AuthenticatedClient.GetFromJsonAsync<JsonObject>(Comparison((-60, -40), (-10, 0)));

        answer!["differences"]!.AsArray().Select(d => ((string?)d!["part"], (string?)d["before"], (string?)d["after"]))
            .Should().Equal(("Version", "3.4.0", "3.4.1"));
        (await AuthenticatedClient.GetAsync(Comparison((-40, -60), (-10, 0)))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await AuthenticatedClient.GetAsync(Comparison((-60, -40), (0, -10)))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await AuthenticatedClient.GetAsync($"{Route}/comparison")).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        using var limited = await CreateHistoryClampedClientAsync();
        var seen = await limited.GetFromJsonAsync<JsonObject>(Comparison((-60, -40), (-10, 0)));
        seen!["a"]!["configurations"]!.AsArray().Should().BeEmpty();
        seen["differences"].Should().BeNull();
    }

    [Theory]
    [InlineData("therapy.read", HttpStatusCode.OK)]
    [InlineData("devices.read", HttpStatusCode.Forbidden)]
    public async Task Reading_needs_the_permission_profiles_need(string permission, HttpStatusCode expected)
    {
        await using var conn = await OpenPostgresAsync();
        var (_, token) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, Fixture.TenantId, "Reader", [permission]);
        using var client = AuthTestHelpers.CreateAuthenticatedSubjectClient(Fixture, token);

        (await client.GetAsync(Route)).StatusCode.Should().Be(expected);
        (await client.GetAsync(Comparison((-2, -1), (-1, 0)))).StatusCode.Should().Be(expected);
    }

    [Fact]
    public async Task A_limited_reader_is_told_nothing_of_the_time_before_the_last_24_hours()
    {
        await PostStatusAsync(-50, Configuration("3.4.0"));
        await PostStatusAsync(-40, Configuration("3.4.1"));
        await PostStatusAsync(-20, Configuration("3.4.1"));
        await PostStatusAsync(-1, Configuration("3.4.2"));
        using var limited = await CreateHistoryClampedClientAsync();

        var history = await ReadAsync(limited, -60);

        Hour(history["from"]).Should().Be(-24);
        history["unknown"]!.AsArray().Should().BeEmpty();
        history["configurations"]!.AsArray().Select(c => (string?)c!["version"]).Should().Equal("3.4.1", "3.4.2");
    }

    [Fact]
    public async Task A_window_that_ends_before_it_starts_is_refused()
    {
        var response = await AuthenticatedClient.GetAsync($"{Route}?from=2026-01-02&to=2026-01-01");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await AuthenticatedClient.GetAsync($"{Route}?to=0001-01-02")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_deleted_status_sent_again_adds_nothing()
    {
        var id = await PostStatusAsync(-9, Configuration("3.3.0"));
        (await AuthenticatedClient.DeleteAsync($"/api/v1/devicestatus/{id}")).EnsureSuccessStatusCode();
        await ClearHistoryAsync();

        await PostStatusAsync(-9, Configuration("3.3.0"), id);

        (await ConfigurationsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_document_with_text_the_store_cannot_hold_is_stored_and_read()
    {
        var document = Document("""{"runningConfig":{"version":"4.0.0","syncedPrefs":{"openapsmb_max_iob":1e999999}},"\ud800\ud800":1}""");

        (await AuthenticatedClient.PutAsJsonAsync("/api/v3/settings/aaps", document)).StatusCode.Should().Be(HttpStatusCode.Created);

        (await ConfigurationsAsync()).Select(c => (string?)c!["version"]).Should().Equal("4.0.0");
    }

    [Fact]
    public async Task The_backfill_gives_the_history_the_uploads_gave_and_leaves_deleted_statuses_out()
    {
        var deleted = await PostStatusAsync(-9, Configuration("3.3.0"));
        await PostStatusAsync(-8, Configuration("3.4.0"));
        await PostStatusAsync(-7, Configuration("3.4.0"));
        await PostStatusAsync(-6, null);
        await PostStatusAsync(-5, Configuration("3.4.1"));
        await PostStatusAsync(-4, Configuration("3.4.0"));
        await PutDocumentAsync(-2, "Dana-i", clients: 1);
        (await AuthenticatedClient.DeleteAsync($"/api/v1/devicestatus/{deleted}")).EnsureSuccessStatusCode();
        await ClearHistoryAsync();
        await PostStatusAsync(1, Configuration("9.9.9"));
        await ClearHistoryAsync();
        await PostStatusAsync(-1, null);

        var runs = await RunBackfillAsync();

        runs.Should().BeGreaterThan(1, "a run stops after its pages and the next goes on from there");
        var history = await ConfigurationsAsync();
        history.Select(c => ((string?)c!["version"], Hour(c["mills"]), Hour(c["lastSeenMills"])))
            .Should().Equal(("3.4.0", -8, -7), ("3.4.1", -5, -5), ("3.4.0", -4, -4), ("4.0.0", -2, -2));

        await RunBackfillAsync();
        JsonNode.DeepEquals(await ConfigurationsAsync(), history).Should().BeTrue("a second run changes nothing");
    }

    private string Comparison((int From, int To) a, (int From, int To) b)
    {
        return $"{Route}/comparison?aFrom={Iso(a.From)}&aTo={Iso(a.To)}&bFrom={Iso(b.From)}&bTo={Iso(b.To)}";

        string Iso(int hour) => Uri.EscapeDataString(_now.AddHours(hour).ToString("O"));
    }

    private int? Hour(JsonNode? mills) =>
        mills is null ? null : (int)Math.Round(((long)mills - _now.ToUnixTimeMilliseconds()) / 3_600_000d);

    private async Task<JsonObject> ReadAsync(HttpClient client, int fromHour) =>
        (await client.GetFromJsonAsync<JsonObject>($"{Route}?from={Uri.EscapeDataString(_now.AddHours(fromHour).ToString("O"))}"))!;

    /// <summary>The configurations without the time they are known until, which for the newest is now.</summary>
    private async Task<JsonArray> ConfigurationsAsync()
    {
        var configurations = (await ReadAsync(AuthenticatedClient, -24))["configurations"]!.AsArray();
        foreach (var configuration in configurations)
            configuration!.AsObject().Remove("knownUntilMills");
        return configurations;
    }

    private static JsonObject Configuration(string version) => new()
    {
        ["aps"] = "SMB",
        ["apsConfiguration"] = new JsonObject { ["openapsmb_max_iob"] = 7.5, ["unlisted"] = 1 },
        ["insulin"] = 5,
        ["sensitivity"] = 2,
        ["pump"] = "Dana-i",
        ["version"] = version,
    };

    private async Task<string> PostStatusAsync(int hour, JsonObject? configuration, string? sentAs = null)
    {
        var at = _now.AddHours(hour);
        var id = sentAs ?? Guid.NewGuid().ToString("N")[..24];
        var status = new JsonObject
        {
            ["_id"] = id,
            ["app"] = "AAPS",
            ["device"] = "openaps://phone",
            ["date"] = at.ToUnixTimeMilliseconds(),
            ["created_at"] = at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            ["uploaderBattery"] = 80,
        };
        if (configuration is not null)
            status["configuration"] = configuration;
        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/devicestatus", new[] { status })).EnsureSuccessStatusCode();
        return id;
    }

    private string Signed(int hour, string pump, int clients) => JsonSerializer.Serialize(new
    {
        signedAt = _now.AddHours(hour).ToUnixTimeMilliseconds(),
        runningConfig = new
        {
            version = "4.0.0",
            pump,
            pairedClients = clients,
            syncedPrefs = new { active_plugin_aps = "OpenAPSSMBPlugin", openapsmb_max_iob = 7.5 },
        },
    });

    private async Task PutDocumentAsync(int hour, string pump, int clients)
    {
        (await AuthenticatedClient.PutAsJsonAsync("/api/v3/settings/aaps", Document(Signed(hour, pump, clients)))).EnsureSuccessStatusCode();
    }

    private JsonObject Document(string signed) => new()
    {
        ["date"] = _now.AddDays(-9).ToUnixTimeMilliseconds(),
        ["app"] = "AAPS",
        ["device"] = "phone",
        ["schemaVersion"] = 2,
        ["signed"] = signed,
        ["signature"] = Guid.NewGuid().ToString(),
    };

    private async Task ClearHistoryAsync()
    {
        await using var conn = await OpenPostgresAsync();
        await conn.PinTenantAsync(Fixture.TenantId);
        await conn.ExecuteAsync("DELETE FROM aid_configurations WHERE tenant_id = @tenant", ("tenant", Fixture.TenantId));
    }

    private async Task<int> RunBackfillAsync()
    {
        var tenant = new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false);
        await using var scope = TenantJobScope.Open(Fixture.Services, tenant, JobScheduler.AuditEndpointOf(AidConfigurationBackfillJob.JobName));
        var job = new AidConfigurationBackfillJob(NullLogger<AidConfigurationBackfillJob>.Instance, pageSize: 2, pagesPerRun: 1);
        JobCursor? cursor = null;
        for (var runs = 1; ; runs++)
        {
            var outcome = await job.RunAsync(new JobRun(tenant, cursor, 0, scope.ServiceProvider, DateTimeOffset.UtcNow), default);
            if (outcome == JobOutcome.Done)
                return runs;
            cursor = outcome.Should().BeOfType<JobOutcome.Resumed>().Subject.Cursor;
        }
    }
}
