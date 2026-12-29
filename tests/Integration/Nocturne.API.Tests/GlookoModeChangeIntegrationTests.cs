using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Connectors.Glooko;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Services;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Connectors;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// One Glooko account, read in one mode and then in another, from the connector to the stored rows. Each mode names the
/// same record otherwise, so whatever the modes and the syncs, each record is stored once.
/// </summary>
[Collection(ApiIntegrationShards.Eight)]
[Trait("Category", "Integration")]
public class GlookoModeChangeIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Connector = "glooko";

    private static readonly DateTime Recent = DateTime.UtcNow.Date.AddDays(-7);

    /// <summary>Before what V2 and V3 read.</summary>
    private static readonly DateTime Old = DateTime.UtcNow.Date.AddDays(-300);

    /// <summary>The kinds of record that every day of the account holds, by the table they are stored in.</summary>
    private static readonly string[] Kinds =
        ["pump bolus", "pen bolus", "pen basal", "bolus carbs", "meal", "scheduled", "suspend", "suspended", "check", "glucose", "reservoir", "food"];

    private readonly List<DateTime> _days = [Recent, Old];
    private bool _refused;

    public override async Task DisposeAsync()
    {
        await InScopeAsync(services => services.GetRequiredService<IConnectorConfigurationService>().DeleteConfigurationAsync(Connector));
        await base.DisposeAsync();
    }

    private static string Iso(DateTime at) => at.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static long X(DateTime at) => new DateTimeOffset(at).ToUnixTimeSeconds();

    /// <summary>The records Glooko holds, by the path that serves them and the property they are in, each with its time.</summary>
    private Dictionary<string, (string Property, (DateTime At, JsonObject Record)[] Records)> Feeds()
    {
        (DateTime, JsonObject)[] Daily(int hour, Func<DateTime, string, JsonObject> record) =>
            [.. _days.Select(day => day.AddHours(hour)).Select(at => (at, record(at, $"{hour}-{at:yyyyMMdd}")))];

        return new()
        {
            ["/api/v2/pumps/normal_boluses"] = ("normalBoluses", Daily(8, (at, id) => new()
                { ["guid"] = id, ["pumpTimestamp"] = Iso(at), ["timestamp"] = Iso(at), ["insulinDelivered"] = 4, ["carbsInput"] = 45 })),
            ["/api/v2/pumps/injection_boluses"] = ("injectionBoluses", Daily(9, (at, id) => new()
                { ["guid"] = id, ["pumpTimestamp"] = Iso(at), ["insulinDelivered"] = 5, ["name"] = "Admelog" })),
            ["/api/v2/pumps/injection_basals"] = ("injectionBasals", Daily(22, (at, id) => new()
                { ["guid"] = id, ["pumpTimestamp"] = Iso(at), ["insulinDelivered"] = 18, ["name"] = "Tresiba" })),
            ["/api/v2/pumps/scheduled_basals"] = ("scheduledBasals", Daily(1, (at, id) => new()
                { ["guid"] = id, ["pumpTimestamp"] = Iso(at), ["timestamp"] = Iso(at), ["rate"] = 0.85, ["duration"] = 3600 })),
            ["/api/v2/pumps/suspend_basals"] = ("suspendBasals", Daily(3, (at, id) => new()
                { ["guid"] = id, ["pumpTimestamp"] = Iso(at), ["timestamp"] = Iso(at), ["duration"] = 1800 })),
            ["/api/v2/readings"] = ("readings", Daily(7, (at, id) => new()
                { ["guid"] = id, ["timestamp"] = Iso(at), ["value"] = 11000 })),
            ["/api/v2/cgm/readings"] = ("readings", Daily(10, (at, id) => new()
                { ["guid"] = id, ["display_time"] = Iso(at), ["bg_value"] = 12000 })),
            ["/api/v2/cgm/egvs"] = ("egvs", Daily(10, (at, id) => new()
                { ["guid"] = id, ["displayTime"] = Iso(at), ["glucoseValue"] = 12000 })),
            ["/api/v2/foods"] = ("foods", Daily(12, (at, id) => new()
            {
                ["guid"] = $"f{id}", ["timestamp"] = Iso(at), ["pumpTimestamp"] = Iso(at), ["name"] = "Rice", ["carbs"] = 60,
                ["numberOfServings"] = 1,
            })),
            ["/api/v2/pumps/events"] = ("events", Daily(14, (at, id) => new()
                { ["guid"] = id, ["pumpTimestamp"] = Iso(at), ["type"] = "reservoir_change" })),
            ["/api/v3/users/summary/histories"] = ("histories", Daily(12, (at, id) => new()
            {
                ["type"] = "meals", ["guid"] = $"m{id}", ["item"] = new JsonObject
                {
                    ["guid"] = $"m{id}", ["timestamp"] = Iso(at), ["type"] = "lunch", ["carbs"] = 60,
                    ["foods"] = new JsonArray(new JsonObject { ["guid"] = $"f{id}", ["name"] = "Rice", ["carbs"] = 60, ["numberOfServings"] = 1 }),
                },
            })),
        };
    }

    private JsonObject Graph(ILookup<string, string> query, Func<DateTime, bool> within)
    {
        JsonArray Daily(int hour, Func<JsonObject> point) => new([.. _days.Select(day => day.AddHours(hour)).Where(within)
            .Select(at =>
            {
                var drawn = point();
                drawn["x"] = X(at);
                return drawn;
            })]);
        var series = new JsonObject
        {
            ["deliveredBolus"] = Daily(8, () => new() { ["y"] = 4, ["data"] = new JsonObject { ["deliveredUnits"] = 4, ["carbsInput"] = 45 } }),
            ["automaticBolus"] = new JsonArray(),
            ["injectionBolus"] = new JsonArray(),
            ["gkInsulinBolus"] = Daily(9, () => new() { ["y"] = 5, ["value"] = 5, ["name"] = "Admelog" }),
            ["gkInsulinBasal"] = Daily(22, () => new() { ["y"] = 18, ["value"] = 18, ["name"] = "Tresiba" }),
            ["scheduledBasal"] = Daily(1, () => new() { ["y"] = 0.85, ["duration"] = 3600 }),
            ["temporaryBasal"] = new JsonArray(),
            ["suspendBasal"] = Daily(3, () => new() { ["duration"] = 1800 }),
            ["bgNormal"] = Daily(7, () => new() { ["y"] = 110, ["value"] = 11000 }),
            ["cgmNormal"] = Daily(10, () => new() { ["y"] = 120, ["value"] = 12000 }),
            ["reservoirChange"] = Daily(14, () => []),
            ["carbAll"] = Daily(12, () => new() { ["y"] = 50, ["yOrig"] = 60 }),
            ["pumpOp5AutomaticMode"] = Daily(16, () => new() { ["duration"] = 1800 }),
        };
        foreach (var name in series.Select(entry => entry.Key).Where(name => !query["series[]"].Contains(name)).ToList())
            series.Remove(name);
        return new JsonObject { ["series"] = series };
    }

    private HttpResponseMessage Answer(HttpRequestMessage request)
    {
        var uri = request.RequestUri!;
        var query = uri.Query.TrimStart('?').Split('&').Select(pair => pair.Split('=', 2))
            .ToLookup(pair => Uri.UnescapeDataString(pair[0]), pair => Uri.UnescapeDataString(pair[^1]));
        DateTime? Bound(string name) => query[name].FirstOrDefault() is { } at
            ? DateTimeOffset.Parse(at, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).UtcDateTime : null;
        bool Within(DateTime at) => !(at < Bound("startDate")) && !(at > Bound("endDate"));

        if (uri.AbsolutePath == GlookoConstants.V3UsersPath)
            return FakeHttpHandler.Json("""{"currentUser":{"meterUnits":"mgdl","timezone":"Etc/UTC"}}""");
        if (uri.AbsolutePath == GlookoConstants.V3GraphDataPath)
            return FakeHttpHandler.Json(Graph(query, Within).ToJsonString());

        // A cursor is past the last record once it holds the guid of the last page.
        var page = new JsonObject { ["lastPage"] = true, ["lastUpdatedAt"] = Iso(DateTime.UtcNow.AddMinutes(-5)), ["lastGuid"] = "last" };
        if (Feeds().TryGetValue(uri.AbsolutePath, out var feed) && (Bound("startDate") is not null || !query["lastGuid"].Contains("last")))
            page[feed.Property] = new JsonArray([.. feed.Records.Where(record => Within(record.At)).Select(record => record.Record)]);
        return FakeHttpHandler.Json(page.ToJsonString());
    }

    private AsyncServiceScope Scope() => TenantJobScope.Open(
        Fixture.Services,
        new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false),
        "test:glooko-mode");

    private async Task<T> InScopeAsync<T>(Func<IServiceProvider, Task<T>> run)
    {
        await using var scope = Scope();
        return await run(scope.ServiceProvider);
    }

    private Task ConfigureAsync(GlookoReadMode mode, Action<JsonObject>? change = null) => InScopeAsync(async services =>
    {
        var settings = new JsonObject
        {
            ["enabled"] = true,
            ["email"] = "user@example.com",
            ["server"] = GlookoConstants.RegionEU,
            ["useV3Api"] = mode is GlookoReadMode.V3,
            ["useSsv2Sync"] = mode is GlookoReadMode.Ssv2,
            ["v3IncludeCgmBackfill"] = true,
        };
        change?.Invoke(settings);
        var configurations = services.GetRequiredService<IConnectorConfigurationService>();
        await configurations.SaveConfigurationAsync(Connector, JsonSerializer.SerializeToDocument(settings));
        await configurations.SaveSecretsAsync(Connector, new() { ["password"] = "secret" }, null, null);
        return true;
    });

    /// <param name="from">Where a person has "Fill in missing history" start, or null for a sync as the schedule runs it.</param>
    private Task SyncAsync(DateTime? from = null) => InScopeAsync(async services =>
    {
        var configuration = await services.GetRequiredService<IConnectorConfigurationLoader<GlookoConnectorConfiguration>>()
            .LoadForTenantAsync(CancellationToken.None);
        configuration.Enabled.Should().BeTrue();
        var service = new GlookoConnectorService(
            new HttpClient(new FakeHttpHandler(Answer)),
            new ConnectorServerResolver<GlookoConnectorConfiguration>(null, null, null),
            NullLogger<GlookoConnectorService>.Instance,
            Mock.Of<IRetryDelayStrategy>(),
            new SignedInGlookoTokenProvider(),
            TimeProvider.System,
            services.GetRequiredService<IConnectorPublisher>(),
            services.GetRequiredService<IMealMatchLinker>(),
            endpointPause: TimeSpan.Zero);
        var result = await service.SyncDataAsync(
            from is null ? new SyncRequest() : new SyncRequest { From = from, To = DateTime.UtcNow },
            configuration, CancellationToken.None);
        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
        return true;
    });

    private Task<T> ModeAsync<T>(Func<IGlookoModeChange, Task<T>> run) => InScopeAsync(services =>
    {
        var verifier = new GlookoCredentialVerifier(
            new CredentialVerificationTokenProvider<GlookoAuthTokenProvider>(new SignedInGlookoTokenProvider(refuses: _refused)),
            services.GetRequiredService<IConnectorRegistration<GlookoConnectorConfiguration>>(),
            services.GetRequiredKeyedService<IConnectorConfigurationService>(ConnectorServiceKeys.Configuration));
        var overriding = new OverridingServices.Builder().With<IEnumerable<IConnectorCredentialVerifier>>([verifier]).On(services);
        return run((IGlookoModeChange)ActivatorUtilities.CreateInstance(
            overriding, services.GetRequiredService<IGlookoModeChange>().GetType()));
    });

    private Task<GlookoModeStatus> DescribeAsync(GlookoReadMode? asked = null) => ModeAsync(mode =>
        mode.DescribeAsync(asked is null ? null : asked is GlookoReadMode.V3, asked is null ? null : asked is GlookoReadMode.Ssv2, CancellationToken.None));

    private Task<GlookoModeChangeOutcome> ConfirmAsync() => ModeAsync(mode => mode.ConfirmAsync(CancellationToken.None));

    private async Task ChangeToAsync(GlookoReadMode mode)
    {
        await ConfigureAsync(mode);
        (await DescribeAsync()).NeedsConfirmation.Should().BeTrue();
        (await ConfirmAsync()).Should().Be(GlookoModeChangeOutcome.Changed);
        (await DescribeAsync()).Should().BeEquivalentTo(new { InUse = mode, NeedsConfirmation = false, StoredTwice = false });
    }

    /// <summary>What is stored of the account: the kind of each record and its day.</summary>
    private async Task<List<string>> StoredAsync()
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var stored = new List<string>();
        void Add(string kind, IEnumerable<DateTime> at) => stored.AddRange(at.Select(time => Name(kind, time)));

        var boluses = await db.Boluses.Where(row => row.DeletedAt == null).Select(row => new { row.Timestamp, row.Insulin }).ToListAsync();
        Add("pump bolus", boluses.Where(row => row.Insulin == 4).Select(row => row.Timestamp));
        Add("pen bolus", boluses.Where(row => row.Insulin == 5).Select(row => row.Timestamp));
        Add("pen basal", await db.BasalInjections.Where(row => row.DeletedAt == null).Select(row => row.Timestamp).ToListAsync());
        var carbs = await db.CarbIntakes.Where(row => row.DeletedAt == null).Select(row => new { row.Timestamp, row.Carbs }).ToListAsync();
        Add("bolus carbs", carbs.Where(row => row.Carbs == 45).Select(row => row.Timestamp));
        Add("meal", carbs.Where(row => row.Carbs == 60).Select(row => row.Timestamp));
        var basals = await db.TempBasals.Where(row => row.DeletedAt == null).Select(row => new { StartTimestamp = row.Timestamp, row.Rate }).ToListAsync();
        Add("scheduled", basals.Where(row => row.Rate > 0).Select(row => row.StartTimestamp));
        Add("suspend", basals.Where(row => row.Rate == 0).Select(row => row.StartTimestamp));
        var spans = await db.StateSpans.Where(row => row.DeletedAt == null).Select(row => new { row.StartTimestamp, row.State }).ToListAsync();
        Add("suspended", spans.Where(row => row.State == "Suspended").Select(row => row.StartTimestamp));
        Add("automatic", spans.Where(row => row.State == "Automatic").Select(row => row.StartTimestamp));
        Add("check", await db.BGChecks.Where(row => row.DeletedAt == null).Select(row => row.Timestamp).ToListAsync());
        Add("glucose", await db.SensorGlucose.Where(row => row.DeletedAt == null).Select(row => row.Timestamp).ToListAsync());
        Add("reservoir", await db.DeviceEvents.Where(row => row.DeletedAt == null).Select(row => row.Timestamp).ToListAsync());
        Add("food", (await db.ConnectorFoodEntries.Select(row => row.ConsumedAt).ToListAsync()).Select(at => at.UtcDateTime));
        return stored;
    }

    private static string Name(string kind, DateTime at) => $"{kind} {(at.Date == Recent ? "recent" : at.Date == Old ? "old" : at.ToString("o"))}";

    private static IEnumerable<string> All(string when) => Kinds.Select(kind => $"{kind} {when}");

    [Theory]
    [InlineData(GlookoReadMode.V3, GlookoReadMode.Ssv2)]
    [InlineData(GlookoReadMode.V2, GlookoReadMode.Ssv2)]
    [InlineData(GlookoReadMode.Ssv2, GlookoReadMode.V3)]
    [InlineData(GlookoReadMode.Ssv2, GlookoReadMode.V2)]
    [InlineData(GlookoReadMode.V3, GlookoReadMode.V2)]
    public async Task Each_record_is_stored_once_after_a_change_the_next_syncs_and_a_walk_through_older_history(
        GlookoReadMode before, GlookoReadMode after)
    {
        await ConfigureAsync(before);
        await SyncAsync();
        var wholeHistory = before is GlookoReadMode.Ssv2 || after is GlookoReadMode.Ssv2;
        (await StoredAsync()).Should().OnlyHaveUniqueItems().And.Contain("pump bolus recent");

        await ChangeToAsync(after);
        await SyncAsync();
        await SyncAsync();
        await SyncAsync(from: Old.AddDays(-1));

        (await StoredAsync()).Where(row => !row.StartsWith("automatic", StringComparison.Ordinal)).Should().BeEquivalentTo(
            [.. All("recent"), .. wholeHistory ? All("old") : []]);
    }
}
