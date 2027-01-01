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
using Nocturne.API.Services;
using Nocturne.API.Services.Audit;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Services;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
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
        ["pump bolus", "pen bolus", "pen basal", "bolus carbs", "meal", "scheduled", "suspend", "suspended", "check", "glucose", "reservoir", "food", "food of meal", "alarm"];

    private readonly List<DateTime> _days = [Recent, Old];
    private bool _refused;
    private IReadOnlyList<IConnectorDataPurge>? _purges;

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
                ["guid"] = $"f{id}",
                ["timestamp"] = Iso(at),
                ["pumpTimestamp"] = Iso(at),
                ["name"] = "Rice",
                ["carbs"] = 60,
                ["numberOfServings"] = 1,
            })),
            ["/api/v2/pumps/events"] = ("events", Daily(14, (at, id) => new()
            { ["guid"] = id, ["pumpTimestamp"] = Iso(at), ["type"] = "reservoir_change" })),
            [GlookoConstants.Ssv2AlarmsPath] = ("alarms", Daily(15, (at, id) => new()
            { ["guid"] = id, ["pump_timestamp"] = Iso(at), ["value"] = "raw_occlusion", ["alarm_severity"] = "hazard" })),
            ["/api/v3/users/summary/histories"] = ("histories", Daily(12, (at, id) => new()
            {
                ["type"] = "meals",
                ["guid"] = $"m{id}",
                ["item"] = new JsonObject
                {
                    ["guid"] = $"m{id}",
                    ["timestamp"] = Iso(at),
                    ["type"] = "lunch",
                    ["carbs"] = 60,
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
            ["pumpAlarm"] = Daily(15, () => new() { ["name"] = "Occlusion", ["alarmSeverity"] = "hazard" }),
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

    /// <remarks>As a person, whose deletes are marked and released for re-import, where those of a job are not.</remarks>
    private Task<T> ModeAsync<T>(Func<IGlookoModeChange, Task<T>> run) => InScopeAsync(services =>
    {
        var actor = (AuditContext)services.GetRequiredService<IAuditContext>();
        (actor.IsSystem, actor.SubjectId, actor.SubjectName) = (false, Fixture.OwnerSubjectId, "owner");
        var verifier = new GlookoCredentialVerifier(
            new CredentialVerificationTokenProvider<GlookoAuthTokenProvider>(new SignedInGlookoTokenProvider(refuses: _refused)),
            services.GetRequiredService<IConnectorRegistration<GlookoConnectorConfiguration>>(),
            services.GetRequiredKeyedService<IConnectorConfigurationService>(ConnectorServiceKeys.Configuration));
        var purging = new OverridingServices.Builder()
            .With(_purges ?? services.GetServices<IConnectorDataPurge>()).On(services);
        var overriding = new OverridingServices.Builder()
            .With<IEnumerable<IConnectorCredentialVerifier>>([verifier])
            .With((IDataSourceService)ActivatorUtilities.CreateInstance(
                purging, services.GetRequiredService<IDataSourceService>().GetType()))
            .On(services);
        return run((IGlookoModeChange)ActivatorUtilities.CreateInstance(
            overriding, services.GetRequiredService<IGlookoModeChange>().GetType()));
    });

    private Task<GlookoModeStatus> DescribeAsync(GlookoReadMode? asked = null, Action<Dictionary<string, bool>>? change = null) => ModeAsync(mode =>
    {
        if (asked is null)
            return mode.DescribeAsync(null, CancellationToken.None);
        var unsaved = new Dictionary<string, bool> { ["useV3Api"] = asked is GlookoReadMode.V3, ["useSsv2Sync"] = asked is GlookoReadMode.Ssv2 };
        change?.Invoke(unsaved);
        return mode.DescribeAsync(unsaved, CancellationToken.None);
    });

    /// <param name="mode">The mode the person was asked about, or null for the one of the settings.</param>
    /// <param name="question">What the person was asked, or null for what waits now.</param>
    private async Task<GlookoModeChangeOutcome> ConfirmAsync(GlookoReadMode? mode = null, GlookoModeStatus? question = null)
    {
        question ??= await DescribeAsync();
        return await ModeAsync(change => change.ConfirmAsync(mode ?? question.Asked, question.DeletesTypes, CancellationToken.None));
    }

    private async Task ChangeToAsync(GlookoReadMode mode)
    {
        await ConfigureAsync(mode);
        (await DescribeAsync()).NeedsConfirmation.Should().BeTrue();
        (await ConfirmAsync()).Should().Be(GlookoModeChangeOutcome.Changed);
        (await DescribeAsync()).Should().BeEquivalentTo(
            new { InUse = mode, NeedsConfirmation = false, StoredTwice = false, Importing = true });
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
        Add("alarm", (await db.SystemEvents.Where(row => row.DeletedAt == null).Select(row => row.Mills).ToListAsync()).Select(at => at.ToUtcDateTime()));
        Add("food", (await db.ConnectorFoodEntries.Where(row => row.Status != ConnectorFoodEntryStatus.Deleted).Select(row => row.ConsumedAt).ToListAsync()).Select(at => at.UtcDateTime));
        Add("food of meal", await db.TreatmentFoods
            .Join(db.CarbIntakes.Where(row => row.DeletedAt == null), food => food.CarbIntakeId, row => row.Id, (_, row) => row.Timestamp)
            .ToListAsync());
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
    [InlineData(GlookoReadMode.V2, GlookoReadMode.V3)]
    public async Task Each_record_is_stored_once_after_a_change_the_next_syncs_and_a_walk_through_older_history(
        GlookoReadMode before, GlookoReadMode after)
    {
        await ConfigureAsync(before);
        await SyncAsync();
        var wholeHistory = before is GlookoReadMode.Ssv2 || after is GlookoReadMode.Ssv2;
        (await StoredAsync()).Should().OnlyHaveUniqueItems().And.Contain("pump bolus recent");

        await ChangeToAsync(after);
        await SyncAsync();
        (await DescribeAsync()).Importing.Should().BeFalse();
        await SyncAsync();
        await SyncAsync(from: Old.AddDays(-1));

        var stored = await StoredAsync();
        stored.Should().OnlyHaveUniqueItems();
        stored.Where(row => !row.StartsWith("automatic", StringComparison.Ordinal))
            .Should().BeEquivalentTo([.. All("recent"), .. wholeHistory ? All("old") : []]);
    }

    /// <summary>V2 does not read what a person logged in the app, and V3 stores it under an id that does not say so.</summary>
    [Fact]
    public async Task Carbs_logged_in_the_app_stay_on_a_change_to_V2_and_the_others_are_stored_once()
    {
        await ConfigureAsync(GlookoReadMode.V3);
        await SyncAsync();
        var logged = Guid.CreateVersion7();
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            db.CarbIntakes.Add(new Nocturne.Infrastructure.Data.Entities.V4.CarbIntakeEntity
            {
                Id = logged,
                TenantId = Fixture.TenantId,
                Timestamp = Recent.AddHours(18),
                Carbs = 25,
                DataSource = DataSources.GlookoConnector,
                LegacyId = "glooko_0123456789abcdef",
            });
            await db.SaveChangesAsync();
        }

        await ChangeToAsync(GlookoReadMode.V2);

        (await StoredAsync()).Should().NotContain(["bolus carbs recent", "meal recent"]);
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            (await db.CarbIntakes.Where(row => row.DeletedAt == null).Select(row => row.Id).ToListAsync()).Should().Equal(logged);
        await SyncAsync();
        (await StoredAsync()).Should().OnlyHaveUniqueItems().And.Contain(["bolus carbs recent", "meal recent"]);
    }

    /// <summary>The oldest day that a change reads again has the records of the new mode, and the one before those of the old.</summary>
    [Fact]
    public async Task The_days_around_the_start_of_what_is_read_again_are_stored_once_over_two_changes()
    {
        var start = GlookoConnectorService.FullWalkStart(DateTime.UtcNow).Date;
        _days.Clear();
        _days.AddRange([start.AddDays(1), start.AddDays(2), Recent]);
        await ConfigureAsync(GlookoReadMode.V2);
        await SyncAsync();

        foreach (var mode in new[] { GlookoReadMode.V3, GlookoReadMode.V2, GlookoReadMode.Ssv2 })
        {
            await ChangeToAsync(mode);
            await SyncAsync();
            (await StoredAsync()).Should().OnlyHaveUniqueItems().And.Contain(
                _days.Select(day => Name("pump bolus", day.AddHours(8))));
            (await DescribeAsync()).Should().BeEquivalentTo(new { NeedsConfirmation = false, StoredTwice = false });
        }
    }

    /// <summary>The state goes with the configuration, and the records stay.</summary>
    [Theory]
    [InlineData(GlookoReadMode.Ssv2, GlookoReadMode.V3)]
    [InlineData(GlookoReadMode.V2, GlookoReadMode.V3)]
    [InlineData(GlookoReadMode.V3, GlookoReadMode.Ssv2)]
    public async Task A_connector_that_is_set_up_again_goes_on_in_the_mode_of_its_records(GlookoReadMode before, GlookoReadMode asked)
    {
        await ConfigureAsync(before);
        await SyncAsync();
        await InScopeAsync(services => services.GetRequiredService<IConnectorConfigurationService>().DeleteConfigurationAsync(Connector));

        await ConfigureAsync(asked);
        await ConfigureAsync(asked);
        await SyncAsync();

        (await StoredAsync()).Should().OnlyHaveUniqueItems();
        (await DescribeAsync()).Should().BeEquivalentTo(new { Asked = asked, InUse = before, NeedsConfirmation = true });
    }

    /// <summary>The default mode is saved first, and corrected before anything is read in it.</summary>
    [Fact]
    public async Task A_mode_that_no_sync_used_is_not_taken_for_the_one_of_the_records()
    {
        await ConfigureAsync(GlookoReadMode.Ssv2);
        await SyncAsync();
        await InScopeAsync(services => services.GetRequiredService<IConnectorConfigurationService>().DeleteConfigurationAsync(Connector));

        await ConfigureAsync(GlookoReadMode.V3);
        await ConfigureAsync(GlookoReadMode.Ssv2);
        await SyncAsync();

        (await StoredAsync()).Should().OnlyHaveUniqueItems();
        (await DescribeAsync()).Should().BeEquivalentTo(new { InUse = GlookoReadMode.Ssv2, NeedsConfirmation = false });
    }

    /// <summary>Granular sync reads the settings and the modes of a pump as they are, not as they were.</summary>
    [Fact]
    public async Task Profiles_and_pump_modes_of_old_dates_stay_on_a_change_to_granular_sync()
    {
        await ConfigureAsync(GlookoReadMode.V3);
        await SyncAsync(from: Old.AddDays(-1));
        var profile = Guid.CreateVersion7();
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            db.TherapySettings.Add(new Nocturne.Infrastructure.Data.Entities.V4.TherapySettingsEntity
            {
                Id = profile,
                TenantId = Fixture.TenantId,
                Timestamp = Old,
                ProfileName = "Pump",
                DataSource = DataSources.GlookoConnector,
                LegacyId = "glooko_profile_old",
            });
            await db.SaveChangesAsync();
        }

        await ChangeToAsync(GlookoReadMode.Ssv2);

        (await StoredAsync()).Should().Contain(["automatic old", "automatic recent"]).And.NotContain("pump bolus old");
        await using var after = Fixture.CreateDbContext(Fixture.TenantId);
        (await after.TherapySettings.AnyAsync(row => row.Id == profile && row.DeletedAt == null)).Should().BeTrue();
    }

    private async Task<int> LiveAsync(string row) => (await StoredAsync()).Count(stored => stored == row);

    /// <summary>Has the account read in <paramref name="mode"/> as a release without this change did, over the records of another one.</summary>
    private Task ForceAsync(GlookoReadMode mode) => StateAsync(new GlookoReadState(mode));

    private Task StateAsync(GlookoReadState state) => InScopeAsync(services =>
        services.GetRequiredService<IConnectorConfigurationRepository>().SetVendorStateAsync(
            Connector, ConnectorVendorStateKeys.ReadMode, state.ToJson(), CancellationToken.None));

    /// <summary>The settings can change without the page, as those of the server configuration do.</summary>
    [Fact]
    public async Task A_mode_nobody_confirmed_does_not_start_and_new_records_come_in_the_old_one()
    {
        await ConfigureAsync(GlookoReadMode.V3);
        await SyncAsync();
        await ConfigureAsync(GlookoReadMode.Ssv2);
        _days.Add(Recent.AddDays(1));

        await SyncAsync(from: Recent);

        (await StoredAsync()).Should().OnlyHaveUniqueItems()
            .And.Contain($"pump bolus {Recent.AddDays(1).AddHours(8):o}").And.NotContain("pump bolus old");
        (await DescribeAsync()).Should().BeEquivalentTo(new
        {
            Asked = GlookoReadMode.Ssv2,
            InUse = GlookoReadMode.V3,
            NeedsConfirmation = true,
            DeletesFrom = (DateTime?)null,
            StoredTwice = false,
        });
    }

    /// <summary>An upgrade finds a connector that was off, so no sync has stored its mode when the setting changes.</summary>
    [Fact]
    public async Task The_mode_before_a_change_of_the_setting_is_kept_when_no_sync_stored_it()
    {
        await ConfigureAsync(GlookoReadMode.V3);
        await SyncAsync();
        await InScopeAsync(services => services.GetRequiredService<IConnectorConfigurationRepository>()
            .RemoveVendorStateAsync(Connector, ConnectorVendorStateKeys.ReadMode, CancellationToken.None));

        await ConfigureAsync(GlookoReadMode.Ssv2);
        await SyncAsync();

        (await DescribeAsync()).Should().BeEquivalentTo(new { InUse = GlookoReadMode.V3, NeedsConfirmation = true });
        (await StoredAsync()).Should().OnlyHaveUniqueItems().And.NotContain("pump bolus old");
    }

    [Fact]
    public async Task A_connector_without_records_starts_in_the_mode_of_the_settings()
    {
        _days.Clear();
        await ConfigureAsync(GlookoReadMode.V3);
        await SyncAsync();
        await ConfigureAsync(GlookoReadMode.Ssv2);
        (await DescribeAsync()).NeedsConfirmation.Should().BeFalse();
        await SyncAsync();

        (await DescribeAsync()).Should().BeEquivalentTo(new { InUse = GlookoReadMode.Ssv2, NeedsConfirmation = false });
    }

    [Theory]
    [InlineData("refused", GlookoModeChangeOutcome.SignInFailed)]
    [InlineData("off", GlookoModeChangeOutcome.ConnectorOff)]
    [InlineData("running", GlookoModeChangeOutcome.SyncRunning)]
    public async Task A_change_that_cannot_be_read_again_deletes_nothing(string obstacle, GlookoModeChangeOutcome outcome)
    {
        await ConfigureAsync(GlookoReadMode.V3);
        await SyncAsync();
        var before = await StoredAsync();
        await ConfigureAsync(GlookoReadMode.Ssv2);
        if (obstacle == "off")
            await InScopeAsync(async services =>
            {
                await services.GetRequiredService<IConnectorConfigurationService>().SetActiveAsync(Connector, false);
                return true;
            });
        _refused = obstacle == "refused";
        using var running = obstacle == "running"
            ? Fixture.Services.GetRequiredService<TenantRunGuard>().TryAcquire(Fixture.TenantId, Connector) : null;

        (await ConfirmAsync()).Should().Be(outcome);

        (await StoredAsync()).Should().BeEquivalentTo(before);
        (await DescribeAsync()).Should().BeEquivalentTo(new { InUse = GlookoReadMode.V3, NeedsConfirmation = true });
    }

    private sealed class FailingPurge : IConnectorDataPurge
    {
        public string ConnectorName => "Glooko";

        public Task<IReadOnlyList<ConnectorRecordStats>> DescribeAsync(DateTime? since, DateTime last24Hours, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ConnectorRecordStats>>([]);

        public Task<IReadOnlyDictionary<string, long>> PurgeAsync(
            bool allowReimport, IAuditContext auditContext, DateTime? from, CancellationToken ct) =>
            throw new ConnectorStoreUnavailableException("down", new TimeoutException());
    }

    [Theory]
    [InlineData(GlookoReadMode.V3, GlookoReadMode.Ssv2)]
    [InlineData(GlookoReadMode.Ssv2, GlookoReadMode.V3)]
    public async Task A_delete_that_fails_part_way_leaves_the_old_mode_in_use_and_can_be_confirmed_again(
        GlookoReadMode before, GlookoReadMode after)
    {
        await ConfigureAsync(before);
        await SyncAsync();
        await ConfigureAsync(after);

        _purges = [new FailingPurge()];
        (await ConfirmAsync()).Should().Be(GlookoModeChangeOutcome.DeleteFailed);
        _purges = null;

        (await LiveAsync("pump bolus recent")).Should().Be(0);
        (await DescribeAsync()).Should().BeEquivalentTo(new { InUse = before, NeedsConfirmation = true, DeleteStopped = true });
        await SyncAsync();
        (await StoredAsync()).Should().OnlyHaveUniqueItems().And.Contain("pump bolus recent", "the old mode reads again what is gone");
        (await DescribeAsync()).Should().BeEquivalentTo(new { InUse = before, NeedsConfirmation = true, DeleteStopped = true });

        (await ConfirmAsync()).Should().Be(GlookoModeChangeOutcome.Changed);
        (await DescribeAsync()).DeleteStopped.Should().BeFalse();
        await SyncAsync();
        (await StoredAsync()).Should().OnlyHaveUniqueItems().And.Contain("pump bolus recent");
    }

    /// <summary>With nothing left stored, a change that did not end still waits.</summary>
    [Fact]
    public async Task A_stopped_delete_is_not_forgotten_when_it_left_no_records()
    {
        _days.Clear();
        await ConfigureAsync(GlookoReadMode.V3);
        await InScopeAsync(services => services.GetRequiredService<IConnectorConfigurationRepository>().SetVendorStateAsync(
            Connector, ConnectorVendorStateKeys.ReadMode,
            new GlookoReadState(GlookoReadMode.V2, DeleteStopped: true).ToJson(), CancellationToken.None));

        await SyncAsync();

        (await DescribeAsync()).Should().BeEquivalentTo(
            new { Asked = GlookoReadMode.V3, InUse = GlookoReadMode.V2, NeedsConfirmation = true, DeleteStopped = true });
    }

    [Fact]
    public async Task What_a_person_changed_and_deleted_is_counted_before_and_is_as_Glooko_has_it_after()
    {
        await ConfigureAsync(GlookoReadMode.V3);
        await SyncAsync();
        using var person = AuthTestHelpers.CreateBearerClient(
            Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, Fixture.OwnerSubjectId));
        async Task<JsonNode> RecordAsync(string kind, string amount, double value) =>
            JsonNode.Parse(await person.GetStringAsync($"/api/v4/{kind}"))!["data"]!.AsArray()
                .Single(row => row![amount]!.GetValue<double>() == value)!;
        var bolus = await RecordAsync("insulin/boluses", "insulin", 4);
        (await person.PutAsJsonAsync(
            $"/api/v4/insulin/boluses/{bolus["id"]}",
            new JsonObject { ["timestamp"] = bolus["timestamp"]!.DeepClone(), ["insulin"] = 1 })).EnsureSuccessStatusCode();
        var meal = await RecordAsync("nutrition/carbs", "carbs", 60);
        (await person.DeleteAsync($"/api/v4/nutrition/carbs/{meal["id"]}")).EnsureSuccessStatusCode();
        await SyncAsync();
        (await LiveAsync("pump bolus recent") + await LiveAsync("meal recent")).Should().Be(0);

        (await DescribeAsync(GlookoReadMode.Ssv2)).Should().BeEquivalentTo(
            new { NeedsConfirmation = true, EditedRecords = 1, DeletedRecords = 1, InUse = GlookoReadMode.V3 });
        await ChangeToAsync(GlookoReadMode.Ssv2);
        await SyncAsync();

        (await StoredAsync()).Should().OnlyHaveUniqueItems().And.Contain(["pump bolus recent", "meal recent", "food of meal recent"]);
    }

    /// <summary>
    /// A kind the new mode does not read keeps its records. Turned on later it adds no copy of them, and is read again once
    /// a person confirms that.
    /// </summary>
    [Theory]
    [InlineData(GlookoReadMode.Ssv2, GlookoReadMode.V3, "v3IncludeCgmBackfill", "glucose", SyncDataType.Glucose)]
    [InlineData(GlookoReadMode.V3, GlookoReadMode.Ssv2, "syncManualBG", "check", SyncDataType.ManualBG)]
    [InlineData(GlookoReadMode.V3, GlookoReadMode.Ssv2, "syncDeviceEvents", "reservoir", SyncDataType.DeviceEvents)]
    [InlineData(GlookoReadMode.V3, GlookoReadMode.Ssv2, "syncDeviceEvents", "alarm", SyncDataType.DeviceEvents)]
    [InlineData(GlookoReadMode.Ssv2, GlookoReadMode.V2, "syncFood", "food", SyncDataType.Food)]
    public async Task A_kind_that_was_off_at_the_change_stays_and_is_asked_about_when_it_is_turned_on(
        GlookoReadMode before, GlookoReadMode after, string setting, string kind, SyncDataType type)
    {
        async Task<List<string>> OfKindAsync() => (await StoredAsync()).Where(row => row == $"{kind} recent" || row == $"{kind} old").ToList();
        await ConfigureAsync(before);
        await SyncAsync();
        var stored = await OfKindAsync();
        await ConfigureAsync(after, settings => settings[setting] = false);
        (await ConfirmAsync()).Should().Be(GlookoModeChangeOutcome.Changed);
        await SyncAsync();
        (await OfKindAsync()).Should().BeEquivalentTo(stored);
        (await DescribeAsync()).Should().BeEquivalentTo(new { NeedsConfirmation = false, StoredTwice = false });

        await ConfigureAsync(after);
        await SyncAsync(from: Old.AddDays(-1));
        (await OfKindAsync()).Should().BeEquivalentTo(stored);
        var others = await LiveIdsAsync();
        (await DescribeAsync()).Should().BeEquivalentTo(
            new { Asked = after, InUse = after, NeedsConfirmation = true, TurnedOn = new[] { type }, OnlyTurnedOn = true });

        (await ConfirmAsync()).Should().Be(GlookoModeChangeOutcome.Changed);
        (await LiveIdsAsync()).Should().BeEquivalentTo(others, "the bolus is of a kind the question was not about");
        (await LiveAsync($"{kind} recent")).Should().Be(0);
        await SyncAsync();
        await SyncAsync(from: Old.AddDays(-1));

        (await OfKindAsync()).Should().OnlyHaveUniqueItems().And.Contain($"{kind} recent");
        (await DescribeAsync()).Should().BeEquivalentTo(new { NeedsConfirmation = false, StoredTwice = false });
    }

    /// <summary>Nothing of it can be stored twice, so its history comes without a question.</summary>
    [Fact]
    public async Task A_kind_that_was_off_and_empty_at_the_change_is_read_from_its_start_when_it_is_turned_on()
    {
        await ConfigureAsync(GlookoReadMode.V3, settings => settings["v3IncludeCgmBackfill"] = false);
        await SyncAsync();
        await ConfigureAsync(GlookoReadMode.Ssv2, settings => settings["syncGlucose"] = false);
        (await ConfirmAsync()).Should().Be(GlookoModeChangeOutcome.Changed);
        await SyncAsync();

        await ConfigureAsync(GlookoReadMode.Ssv2);
        (await DescribeAsync()).NeedsConfirmation.Should().BeFalse();
        await SyncAsync();

        (await StoredAsync()).Where(row => row.StartsWith("glucose", StringComparison.Ordinal))
            .Should().BeEquivalentTo(["glucose recent", "glucose old"]);
    }

    private async Task<List<Guid>> LiveIdsAsync()
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return await db.Boluses.Where(row => row.DeletedAt == null).Select(row => row.Id).ToListAsync();
    }

    /// <summary>Another person can change the settings, or confirm, while the question is open.</summary>
    [Fact]
    public async Task An_answer_to_a_question_that_is_no_longer_asked_deletes_nothing()
    {
        await ConfigureAsync(GlookoReadMode.V3);
        await SyncAsync();
        var before = await LiveIdsAsync();

        (await ConfirmAsync(GlookoReadMode.V3)).Should().Be(GlookoModeChangeOutcome.NotWaiting);
        await ConfigureAsync(GlookoReadMode.Ssv2);
        (await ConfirmAsync(GlookoReadMode.V2)).Should().Be(GlookoModeChangeOutcome.NotWaiting);

        (await LiveIdsAsync()).Should().BeEquivalentTo(before);
    }

    /// <summary>The delete with a start date takes the rows of its own tenant only, on tables that a policy keeps apart.</summary>
    [Fact]
    public async Task A_change_reaches_no_record_of_another_tenant()
    {
        await ConfigureAsync(GlookoReadMode.Ssv2);
        await SyncAsync();
        var other = await AuthTestHelpers.SeedTenantAsync(Fixture, $"glooko-{Guid.NewGuid():N}"[..20], "Other");
        var id = Guid.CreateVersion7();
        await using (var own = Fixture.CreateDbContext(Fixture.TenantId))
        await using (var others = Fixture.CreateDbContext(other))
        {
            var bolus = await own.Boluses.AsNoTracking().SingleAsync(row => row.Insulin == 4 && row.Timestamp > Recent);
            bolus.Id = id;
            bolus.TenantId = other;
            (bolus.DeviceId, bolus.PatientDeviceId, bolus.WriterGrantId) = (null, null, null);
            others.Add(bolus);
            await others.SaveChangesAsync();
        }

        await ChangeToAsync(GlookoReadMode.V3);

        (await LiveAsync("pump bolus recent")).Should().Be(0);
        await using var after = Fixture.CreateDbContext(other);
        (await after.Boluses.Where(row => row.DeletedAt == null).Select(row => row.Id).ToListAsync()).Should().Equal(id);
    }

    /// <summary>V3 reads the recent days again and not the old ones, so its delete of the doses would not end the doubling.</summary>
    [Theory]
    [InlineData(GlookoReadMode.Ssv2, true)]
    [InlineData(GlookoReadMode.V3, false)]
    public async Task Days_that_two_modes_stored_are_repaired_only_when_the_mode_reads_all_of_them_again(GlookoReadMode inUse, bool repairsAll)
    {
        await ConfigureAsync(GlookoReadMode.V3);
        await SyncAsync(from: Old.AddDays(-1));
        await ConfigureAsync(GlookoReadMode.Ssv2);
        await ForceAsync(GlookoReadMode.Ssv2);
        await SyncAsync();
        (await LiveAsync("check recent")).Should().Be(2);
        (await LiveAsync("alarm recent")).Should().Be(2);
        await ConfigureAsync(inUse);
        await ForceAsync(inUse);

        (await DescribeAsync()).Should().BeEquivalentTo(
            new { InUse = inUse, NeedsConfirmation = false, StoredTwice = true, RepairsStoredTwice = repairsAll, TwiceBeforeImport = !repairsAll });
        var stored = await StoredAsync();
        (await ConfirmAsync()).Should().Be(repairsAll ? GlookoModeChangeOutcome.Changed : GlookoModeChangeOutcome.NotWaiting);
        if (!repairsAll)
        {
            (await StoredAsync()).Should().BeEquivalentTo(stored);
            return;
        }

        await SyncAsync();

        (await StoredAsync()).Where(row => row.EndsWith("recent", StringComparison.Ordinal)).Should().OnlyHaveUniqueItems()
            .And.Contain("alarm recent");
        (await DescribeAsync()).StoredTwice.Should().BeFalse();
    }

    /// <summary>The records of a type that is off would stay doubled, and the page would offer the same delete of the doses again.</summary>
    [Fact]
    public async Task Doubled_records_of_a_type_that_is_off_offer_no_repair_until_it_is_on()
    {
        await ConfigureAsync(GlookoReadMode.V3);
        await SyncAsync();
        await ConfigureAsync(GlookoReadMode.Ssv2);
        await ForceAsync(GlookoReadMode.Ssv2);
        await SyncAsync();
        await ConfigureAsync(GlookoReadMode.Ssv2, settings => settings["syncManualBG"] = false);
        var (stored, doses) = (await StoredAsync(), await LiveIdsAsync());
        stored.Count(row => row == "check recent").Should().Be(2);

        (await DescribeAsync()).Should().BeEquivalentTo(
            new
            {
                NeedsConfirmation = false,
                StoredTwice = true,
                RepairsStoredTwice = false,
                NotImportedTwice = new[] { SyncDataType.ManualBG },
                TwiceBeforeImport = false,
            });
        (await ConfirmAsync()).Should().Be(GlookoModeChangeOutcome.NotWaiting);
        (await StoredAsync()).Should().BeEquivalentTo(stored);
        (await LiveIdsAsync()).Should().BeEquivalentTo(doses);

        await StateAsync(new GlookoReadState(GlookoReadMode.Ssv2, NotReadAgain: [nameof(DeviceEvent)]));
        (await DescribeAsync()).Should().BeEquivalentTo(
            new { NeedsConfirmation = true, OnlyTurnedOn = true, StoredTwice = true, RepairsStoredTwice = false });
        (await ConfirmAsync()).Should().Be(GlookoModeChangeOutcome.Changed);
        (await LiveIdsAsync()).Should().BeEquivalentTo(doses, "the import is about the device events alone");

        await ConfigureAsync(GlookoReadMode.Ssv2);
        (await DescribeAsync()).Should().BeEquivalentTo(
            new { StoredTwice = true, RepairsStoredTwice = true, NotImportedTwice = Array.Empty<SyncDataType>() });
        (await ConfirmAsync()).Should().Be(GlookoModeChangeOutcome.Changed);
        await SyncAsync();

        (await StoredAsync()).Should().OnlyHaveUniqueItems().And.Contain("check recent");
        (await DescribeAsync()).StoredTwice.Should().BeFalse();
    }

    /// <summary>A change that waits for another reason goes ahead, and repairs the types that are on.</summary>
    [Theory]
    [InlineData(GlookoReadMode.V2, false)]
    [InlineData(GlookoReadMode.Ssv2, true)]
    public async Task Doubled_records_of_a_type_that_is_off_hold_up_no_other_change(GlookoReadMode asked, bool stopped)
    {
        await ConfigureAsync(GlookoReadMode.V3);
        await SyncAsync();
        await ConfigureAsync(GlookoReadMode.Ssv2);
        await ForceAsync(GlookoReadMode.Ssv2);
        _days.Remove(Old);
        await SyncAsync();
        await StateAsync(new GlookoReadState(GlookoReadMode.Ssv2, DeleteStopped: stopped));
        await ConfigureAsync(asked, settings => settings["syncManualBG"] = false);

        (await DescribeAsync()).Should().BeEquivalentTo(new
        {
            NeedsConfirmation = true,
            OnlyTurnedOn = false,
            RepairsStoredTwice = false,
            NotImportedTwice = new[] { SyncDataType.ManualBG },
        });
        (await ConfirmAsync()).Should().Be(GlookoModeChangeOutcome.Changed);
        await SyncAsync();

        (await LiveAsync("check recent")).Should().Be(2);
        (await LiveAsync("meal recent")).Should().Be(1);
        (await DescribeAsync()).Should().BeEquivalentTo(
            new { InUse = asked, NeedsConfirmation = false, StoredTwice = true, RepairsStoredTwice = false });
    }

    /// <summary>Leaves the blood glucose checks, and the glucose when asked, as two modes stored them, and every other record stored once.</summary>
    private async Task LeaveDoubledAsync(bool glucoseToo)
    {
        _days.Remove(Old);
        await ConfigureAsync(GlookoReadMode.V3);
        await SyncAsync();
        await ConfigureAsync(GlookoReadMode.Ssv2);
        await ForceAsync(GlookoReadMode.Ssv2);
        await SyncAsync();
        await ConfigureAsync(GlookoReadMode.V3, settings => Off(settings, glucoseToo));
        (await ConfirmAsync()).Should().Be(GlookoModeChangeOutcome.Changed);
        await SyncAsync();
        (await LiveAsync("check recent")).Should().Be(2);
        (await LiveAsync("glucose recent")).Should().Be(glucoseToo ? 2 : 1);
        (await LiveAsync("meal recent")).Should().Be(1);

        static void Off(JsonObject settings, bool glucoseToo)
        {
            settings["syncManualBG"] = false;
            settings["v3IncludeCgmBackfill"] = !glucoseToo;
        }
    }

    [Fact]
    public async Task The_import_of_a_turned_on_type_alone_repairs_it_when_no_other_is_doubled()
    {
        await LeaveDoubledAsync(glucoseToo: false);
        await ConfigureAsync(GlookoReadMode.V3);
        var doses = await LiveIdsAsync();

        (await DescribeAsync()).Should().BeEquivalentTo(new
        {
            NeedsConfirmation = true,
            OnlyTurnedOn = true,
            TurnedOn = new[] { SyncDataType.ManualBG },
            StoredTwice = true,
            RepairsStoredTwice = true,
        });
        (await ConfirmAsync()).Should().Be(GlookoModeChangeOutcome.Changed);
        (await LiveIdsAsync()).Should().BeEquivalentTo(doses);
        await SyncAsync();

        (await StoredAsync()).Should().OnlyHaveUniqueItems().And.Contain("check recent");
        (await DescribeAsync()).Should().BeEquivalentTo(new { NeedsConfirmation = false, StoredTwice = false });
    }

    [Fact]
    public async Task The_import_of_a_turned_on_type_names_what_it_repairs_beside_a_type_that_stays_doubled()
    {
        await LeaveDoubledAsync(glucoseToo: true);
        await ConfigureAsync(GlookoReadMode.V3, settings => settings["v3IncludeCgmBackfill"] = false);

        (await DescribeAsync()).Should().BeEquivalentTo(new
        {
            OnlyTurnedOn = true,
            RepairsStoredTwice = false,
            DeletesTypes = new[] { SyncDataType.ManualBG },
            NotImportedTwice = new[] { SyncDataType.Glucose },
            RepairedTwice = new[] { SyncDataType.ManualBG },
        });
        (await ConfirmAsync()).Should().Be(GlookoModeChangeOutcome.Changed);
        await SyncAsync();

        (await LiveAsync("check recent")).Should().Be(1);
        (await DescribeAsync()).Should().BeEquivalentTo(new
        {
            NeedsConfirmation = false,
            StoredTwice = true,
            NotImportedTwice = new[] { SyncDataType.Glucose },
            RepairedTwice = Array.Empty<SyncDataType>(),
        });
    }

    /// <summary>A meal has its food from the entries of the food log that are matched to it, so these are read again with the carbs.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_import_of_turned_on_carbs_keeps_the_food_of_the_meals(bool doubled)
    {
        await ConfigureAsync(GlookoReadMode.V3);
        await SyncAsync();
        await ConfigureAsync(GlookoReadMode.V2, settings => settings["syncCarbIntake"] = false);
        (await ConfirmAsync()).Should().Be(GlookoModeChangeOutcome.Changed);
        await SyncAsync();
        Guid meal, entry;
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            var carbs = await db.CarbIntakes.AsNoTracking().SingleAsync(row => row.Carbs == 60 && row.DeletedAt == null);
            (meal, entry) = (carbs.Id, (await db.ConnectorFoodEntries.SingleAsync()).Id);
            if (doubled)
            {
                (carbs.Id, carbs.LegacyId) = (Guid.CreateVersion7(), "glooko_food_other");
                db.CarbIntakes.Add(carbs);
                await db.SaveChangesAsync();
            }
        }

        await InScopeAsync(services => services.GetRequiredService<IMealMatchLinker>().LinkAsync(entry, meal, 60, 0, CancellationToken.None));
        (await LiveAsync("food of meal recent")).Should().Be(1);
        await ConfigureAsync(GlookoReadMode.V2);

        (await DescribeAsync()).Should().BeEquivalentTo(new
        {
            OnlyTurnedOn = true,
            StoredTwice = doubled,
            MealsWithFood = 0,
            TurnedOn = new[] { SyncDataType.CarbIntake },
            DeletesTypes = new[] { SyncDataType.CarbIntake, SyncDataType.Food },
        });
        (await ConfirmAsync()).Should().Be(GlookoModeChangeOutcome.Changed);
        await SyncAsync();

        (await StoredAsync()).Should().OnlyHaveUniqueItems().And.Contain(["meal recent", "food recent", "food of meal recent"]);
    }

    private Task<JsonNode?> StateAsync() => InScopeAsync(services => services.GetRequiredService<IConnectorConfigurationRepository>()
        .GetVendorStateAsync(Connector, ConnectorVendorStateKeys.ReadMode, CancellationToken.None));

    /// <summary>Leaves the carbs of V3 in the granular mode, with the carbs turned on since and their import stopped.</summary>
    private async Task StopTheImportOfCarbsAsync()
    {
        await ConfigureAsync(GlookoReadMode.V3);
        await SyncAsync();
        await ConfigureAsync(GlookoReadMode.Ssv2, settings => (settings["syncCarbIntake"], settings["syncManualBG"]) = (false, false));
        (await ConfirmAsync()).Should().Be(GlookoModeChangeOutcome.Changed);
        await SyncAsync();
        await ConfigureAsync(GlookoReadMode.Ssv2, settings => settings["syncManualBG"] = false);
        await AddFoodsAsync();

        _purges = [new FailingPurge()];
        (await ConfirmAsync()).Should().Be(GlookoModeChangeOutcome.DeleteFailed);
        _purges = null;
    }

    /// <summary>A state from before the types of a stopped change were stored does not say what the change was about.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stopped_import_of_a_turned_on_type_is_offered_again_and_nothing_else(bool storedBefore)
    {
        await StopTheImportOfCarbsAsync();
        if (storedBefore)
        {
            var state = (await StateAsync())!.AsObject();
            state.Remove("StoppedKinds");
            await StateAsync(GlookoReadState.Read(state)!);
        }

        await SyncAsync();
        var doses = await LiveIdsAsync();
        (await DescribeAsync()).Should().BeEquivalentTo(new
        {
            NeedsConfirmation = true,
            DeleteStopped = true,
            OnlyTurnedOn = true,
            MealsWithFood = 1,
            DeletesTypes = new[] { SyncDataType.CarbIntake, SyncDataType.Food },
        });
        (await ConfirmAsync()).Should().Be(GlookoModeChangeOutcome.Changed);
        (await LiveIdsAsync()).Should().BeEquivalentTo(doses);
        await SyncAsync();

        (await LiveAsync("meal recent")).Should().Be(1);
        (await FoodsAsync()).Should().BeEquivalentTo((new[] { 10m, 20m, 60m }, 0));
        (await DescribeAsync()).Should().BeEquivalentTo(new { NeedsConfirmation = false, DeleteStopped = false });
    }

    [Fact]
    public async Task A_type_turned_on_after_an_import_stopped_waits_for_a_question_of_its_own()
    {
        await StopTheImportOfCarbsAsync();
        await ConfigureAsync(GlookoReadMode.Ssv2);

        (await DescribeAsync()).DeletesTypes.Should().Equal(SyncDataType.CarbIntake, SyncDataType.Food);
        (await ConfirmAsync()).Should().Be(GlookoModeChangeOutcome.Changed);

        (await DescribeAsync()).Should().BeEquivalentTo(
            new { NeedsConfirmation = true, DeleteStopped = false, DeletesTypes = new[] { SyncDataType.ManualBG } });
    }

    [Fact]
    public async Task A_stopped_import_of_a_type_that_is_off_again_waits_until_it_is_on()
    {
        await StopTheImportOfCarbsAsync();

        await ConfigureAsync(GlookoReadMode.Ssv2, settings => (settings["syncCarbIntake"], settings["syncManualBG"]) = (false, false));
        (await DescribeAsync()).Should().BeEquivalentTo(
            new { NeedsConfirmation = false, DeleteStopped = true, DeletesTypes = Array.Empty<SyncDataType>() },
            "the records are missing until the type is on again");
        await ConfigureAsync(GlookoReadMode.Ssv2, settings => settings["syncManualBG"] = false);

        (await DescribeAsync()).Should().BeEquivalentTo(
            new { DeleteStopped = true, DeletesTypes = new[] { SyncDataType.CarbIntake, SyncDataType.Food } });
    }

    /// <summary>The import of another type does not bring back what is missing.</summary>
    [Fact]
    public async Task A_stopped_import_is_still_stopped_after_the_import_of_another_type()
    {
        await StopTheImportOfCarbsAsync();
        await ConfigureAsync(GlookoReadMode.Ssv2, settings => settings["syncCarbIntake"] = false);

        (await DescribeAsync()).DeletesTypes.Should().Equal(SyncDataType.ManualBG);
        (await ConfirmAsync()).Should().Be(GlookoModeChangeOutcome.Changed);
        (await DescribeAsync()).Should().BeEquivalentTo(new { NeedsConfirmation = false, DeleteStopped = true });
        await ConfigureAsync(GlookoReadMode.Ssv2);

        (await DescribeAsync()).Should().BeEquivalentTo(
            new { DeleteStopped = true, DeletesTypes = new[] { SyncDataType.CarbIntake, SyncDataType.Food } });
    }

    [Fact]
    public async Task A_stopped_import_of_a_type_that_is_off_is_still_stopped_after_a_change_of_the_mode()
    {
        await StopTheImportOfCarbsAsync();
        await ConfigureAsync(GlookoReadMode.V3, settings => settings["syncCarbIntake"] = false);
        (await ConfirmAsync()).Should().Be(GlookoModeChangeOutcome.Changed);
        await SyncAsync();
        (await DescribeAsync()).Should().BeEquivalentTo(new { NeedsConfirmation = false, DeleteStopped = true });

        await ConfigureAsync(GlookoReadMode.V3);
        (await DescribeAsync()).Should().BeEquivalentTo(
            new { DeleteStopped = true, DeletesTypes = new[] { SyncDataType.CarbIntake, SyncDataType.Food } });
        (await ConfirmAsync()).Should().Be(GlookoModeChangeOutcome.Changed);
        await SyncAsync();

        (await LiveAsync("meal recent")).Should().Be(1);
        (await FoodsAsync()).Should().BeEquivalentTo((new[] { 10m, 20m, 60m }, 0));
        (await DescribeAsync()).DeleteStopped.Should().BeFalse();
    }

    [Fact]
    public async Task A_stopped_import_does_not_say_that_it_repairs_another_type_that_is_stored_twice()
    {
        await StopTheImportOfCarbsAsync();
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            var check = await db.BGChecks.AsNoTracking().FirstAsync(row => row.DeletedAt == null && row.Timestamp >= Recent);
            (check.Id, check.LegacyId) = (Guid.CreateVersion7(), "glooko_meter_other");
            db.BGChecks.Add(check);
            await db.SaveChangesAsync();
        }

        await ConfigureAsync(GlookoReadMode.Ssv2);

        (await DescribeAsync()).Should().BeEquivalentTo(new
        {
            OnlyTurnedOn = true,
            StoredTwice = true,
            RepairsStoredTwice = false,
            DeletesTypes = new[] { SyncDataType.CarbIntake, SyncDataType.Food },
        });
    }

    /// <summary>A type that is turned on does not make an import of a stopped change of every type.</summary>
    [Fact]
    public async Task A_stopped_change_of_every_type_is_offered_again_as_a_whole_when_the_mode_is_set_back()
    {
        await ConfigureAsync(GlookoReadMode.V3);
        await SyncAsync();
        await ConfigureAsync(GlookoReadMode.Ssv2, settings => settings["syncCarbIntake"] = false);
        (await ConfirmAsync()).Should().Be(GlookoModeChangeOutcome.Changed);
        await SyncAsync();
        await ConfigureAsync(GlookoReadMode.V3);
        _purges = [new FailingPurge()];
        (await ConfirmAsync()).Should().Be(GlookoModeChangeOutcome.DeleteFailed);
        _purges = null;

        await ConfigureAsync(GlookoReadMode.Ssv2);

        var question = await DescribeAsync();
        question.Should().BeEquivalentTo(new { OnlyTurnedOn = false, DeleteStopped = true, TurnedOn = new[] { SyncDataType.CarbIntake } });
        question.DeletesTypes.Should().Contain([SyncDataType.Boluses, SyncDataType.CarbIntake, SyncDataType.Glucose]);
    }

    [Fact]
    public async Task A_stopped_import_is_part_of_a_change_to_another_mode()
    {
        await StopTheImportOfCarbsAsync();
        await ConfigureAsync(GlookoReadMode.V3);

        (await DescribeAsync()).Should().BeEquivalentTo(new { OnlyTurnedOn = false, DeleteStopped = true });
        (await DescribeAsync()).DeletesTypes.Should().Contain([SyncDataType.Boluses, SyncDataType.CarbIntake, SyncDataType.Glucose]);
    }

    /// <summary>Adds to the meal of the recent day a food that a person logged and one of another food log.</summary>
    private async Task AddFoodsAsync()
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var meal = await db.CarbIntakes.SingleAsync(row => row.Carbs == 60 && row.DeletedAt == null && row.Timestamp >= Recent);
        db.TreatmentFoods.Add(new TreatmentFoodEntity
        { Id = Guid.CreateVersion7(), TenantId = Fixture.TenantId, CarbIntakeId = meal.Id, Note = "by hand", Carbs = 10, Portions = 1 });
        var entry = Guid.CreateVersion7();
        db.ConnectorFoodEntries.Add(new ConnectorFoodEntryEntity
        {
            Id = entry,
            TenantId = Fixture.TenantId,
            ConnectorSource = "myfitnesspal-connector",
            ExternalEntryId = "other",
            ConsumedAt = Recent.AddHours(12),
            Carbs = 20,
            Status = ConnectorFoodEntryStatus.Matched,
            MatchedCarbIntakeId = meal.Id,
        });
        db.TreatmentFoods.Add(new TreatmentFoodEntity
        { Id = entry, TenantId = Fixture.TenantId, CarbIntakeId = meal.Id, Note = "other log", Carbs = 20, Portions = 1 });
        await db.SaveChangesAsync();
    }

    /// <summary>What the food lines of the meal of the recent day hold, and the entries that are matched to a deleted meal.</summary>
    private async Task<(List<decimal> Carbs, int Stranded)> FoodsAsync()
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return (
            await db.TreatmentFoods
                .Where(line => db.CarbIntakes.Any(row => row.Id == line.CarbIntakeId && row.Carbs == 60 && row.Timestamp >= Recent))
                .Select(line => line.Carbs).OrderBy(carbs => carbs).ToListAsync(),
            await db.ConnectorFoodEntries.CountAsync(entry => entry.Status == ConnectorFoodEntryStatus.Matched
                && !db.CarbIntakes.Any(row => row.Id == entry.MatchedCarbIntakeId)));
    }

    /// <summary>Only the food of Glooko is read again, and only when it is on. Any other food is the person's.</summary>
    [Theory]
    [InlineData(GlookoReadMode.V3, GlookoReadMode.V2, false)]
    [InlineData(GlookoReadMode.V2, GlookoReadMode.V3, false)]
    [InlineData(GlookoReadMode.V2, GlookoReadMode.Ssv2, false)]
    [InlineData(GlookoReadMode.V3, GlookoReadMode.V2, true)]
    [InlineData(GlookoReadMode.Ssv2, GlookoReadMode.V3, true)]
    public async Task A_meal_that_is_read_again_keeps_its_food(GlookoReadMode before, GlookoReadMode after, bool readsFood)
    {
        await ConfigureAsync(before);
        await SyncAsync();
        await AddFoodsAsync();
        await ConfigureAsync(after, settings => settings["syncFood"] = readsFood);
        (await DescribeAsync()).MealsWithFood.Should().Be(1);

        (await ConfirmAsync()).Should().Be(GlookoModeChangeOutcome.Changed);
        await SyncAsync();

        (await FoodsAsync()).Should().BeEquivalentTo((new[] { 10m, 20m, 60m }, 0));
        await SyncAsync();
        (await FoodsAsync()).Should().BeEquivalentTo((new[] { 10m, 20m, 60m }, 0));
    }

    /// <summary>The line of a food entry did not always have the id of the entry.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_meal_with_older_food_lines_has_each_food_once(bool readsFood)
    {
        await ConfigureAsync(GlookoReadMode.V3);
        await SyncAsync();
        await AddFoodsAsync();
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            foreach (var line in await db.TreatmentFoods.AsNoTracking().Where(line => line.Carbs >= 20).ToListAsync())
                await db.TreatmentFoods.Where(row => row.Id == line.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(row => row.Id, Guid.CreateVersion7()));
        await ConfigureAsync(GlookoReadMode.V2, settings => settings["syncFood"] = readsFood);

        (await ConfirmAsync()).Should().Be(GlookoModeChangeOutcome.Changed);
        await SyncAsync();

        (await FoodsAsync()).Should().BeEquivalentTo((new[] { 10m, 20m, 60m }, 0));
    }

    [Fact]
    public async Task A_meal_keeps_its_food_when_the_delete_of_it_stopped()
    {
        await ConfigureAsync(GlookoReadMode.V3);
        await SyncAsync();
        await AddFoodsAsync();
        await ConfigureAsync(GlookoReadMode.V2);
        _purges = [new FailingPurge()];
        (await ConfirmAsync()).Should().Be(GlookoModeChangeOutcome.DeleteFailed);
        _purges = null;

        await SyncAsync();

        (await FoodsAsync()).Should().BeEquivalentTo((new[] { 10m, 20m, 60m }, 0));
    }

    /// <summary>The entries of a meal that does not come back wait for a match, as they do before they have a meal.</summary>
    [Fact]
    public async Task The_food_of_a_meal_that_Glooko_no_longer_has_is_matched_to_no_meal()
    {
        await ConfigureAsync(GlookoReadMode.V3);
        await SyncAsync();
        await AddFoodsAsync();
        await ConfigureAsync(GlookoReadMode.V2, settings => settings["syncFood"] = false);
        (await ConfirmAsync()).Should().Be(GlookoModeChangeOutcome.Changed);
        _days.Clear();

        await SyncAsync();

        (await FoodsAsync()).Should().BeEquivalentTo((Array.Empty<decimal>(), 0));
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.ConnectorFoodEntries.Select(entry => entry.Status).ToListAsync())
            .Should().Equal(ConnectorFoodEntryStatus.Pending, ConnectorFoodEntryStatus.Pending);
    }

    /// <summary>A type that is on and doubled too needs the whole repair, also beside one that was turned on.</summary>
    [Fact]
    public async Task A_turned_on_type_that_is_not_the_only_doubled_one_leaves_the_whole_repair()
    {
        await ConfigureAsync(GlookoReadMode.V3);
        await SyncAsync();
        await ConfigureAsync(GlookoReadMode.Ssv2);
        await ForceAsync(GlookoReadMode.Ssv2);
        await SyncAsync();
        await StateAsync(new GlookoReadState(GlookoReadMode.Ssv2, NotReadAgain: [nameof(BGCheck)]));

        var status = await DescribeAsync();
        status.Should().BeEquivalentTo(new { OnlyTurnedOn = false, RepairsStoredTwice = true });
        status.DeletesTypes.Should().Contain([SyncDataType.ManualBG, SyncDataType.Boluses]);
        (await ConfirmAsync()).Should().Be(GlookoModeChangeOutcome.Changed);
        await SyncAsync();

        (await StoredAsync()).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task The_import_of_a_turned_on_type_names_none_that_is_doubled_only_before_it()
    {
        _days.Remove(Recent);
        await ConfigureAsync(GlookoReadMode.V3);
        await SyncAsync(from: Old.AddDays(-1));
        await ConfigureAsync(GlookoReadMode.Ssv2);
        await ForceAsync(GlookoReadMode.Ssv2);
        await SyncAsync();
        await ConfigureAsync(GlookoReadMode.V3);
        await StateAsync(new GlookoReadState(GlookoReadMode.V3, NotReadAgain: [nameof(BGCheck)]));

        (await DescribeAsync()).Should().BeEquivalentTo(
            new { OnlyTurnedOn = true, TwiceBeforeImport = true, RepairedTwice = Array.Empty<SyncDataType>() });
    }

    /// <summary>One save can change the mode and turn a type on or off.</summary>
    [Fact]
    public async Task A_question_before_the_save_names_the_types_that_the_form_turns_on_and_off()
    {
        await ConfigureAsync(GlookoReadMode.V3, settings => settings["syncManualBG"] = false);
        await SyncAsync();

        var types = (await DescribeAsync(GlookoReadMode.Ssv2, unsaved =>
        {
            unsaved["syncManualBG"] = true;
            unsaved["syncBoluses"] = false;
        })).DeletesTypes;

        types.Should().Contain(SyncDataType.ManualBG).And.NotContain(SyncDataType.Boluses);
    }

    /// <summary>Another person turns a type on while the question is open, and the change that waits then deletes the doses.</summary>
    [Fact]
    public async Task An_answer_deletes_no_type_that_its_question_did_not_name()
    {
        await ConfigureAsync(GlookoReadMode.V3);
        await SyncAsync();
        await ConfigureAsync(GlookoReadMode.Ssv2);
        await ForceAsync(GlookoReadMode.Ssv2);
        await SyncAsync();
        await StateAsync(new GlookoReadState(GlookoReadMode.Ssv2, NotReadAgain: [nameof(DeviceEvent)]));
        await ConfigureAsync(GlookoReadMode.Ssv2, settings => settings["syncManualBG"] = false);
        var question = await DescribeAsync();
        question.OnlyTurnedOn.Should().BeTrue();
        var stored = await StoredAsync();

        await ConfigureAsync(GlookoReadMode.Ssv2);
        (await ConfirmAsync(question: question)).Should().Be(GlookoModeChangeOutcome.NotWaiting);

        (await StoredAsync()).Should().BeEquivalentTo(stored);
    }

    /// <summary>The repair deletes the doses too, which is more than a doubled marker asks for.</summary>
    [Fact]
    public async Task An_alarm_that_two_modes_stored_alone_asks_for_no_repair()
    {
        await ConfigureAsync(GlookoReadMode.Ssv2);
        await SyncAsync();
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            var alarm = await db.SystemEvents.AsNoTracking().FirstAsync();
            (alarm.Id, alarm.OriginalId) = (Guid.CreateVersion7(), "glooko_alarm_other");
            db.SystemEvents.Add(alarm);
            await db.SaveChangesAsync();
        }

        (await DescribeAsync()).Should().BeEquivalentTo(new { NeedsConfirmation = false, StoredTwice = false });
    }

    /// <summary>A delete of everything leaves no record of the other mode, so the next sync may read from the start again.</summary>
    [Fact]
    public async Task A_delete_of_all_the_synced_data_ends_the_limit_a_change_left()
    {
        await ConfigureAsync(GlookoReadMode.Ssv2);
        await SyncAsync();
        await ChangeToAsync(GlookoReadMode.V3);
        (await DescribeAsync()).ReadsFrom.Should().BeCloseTo(DateTime.UtcNow.AddMonths(-6), TimeSpan.FromDays(3));

        (await InScopeAsync(services => services.GetRequiredService<IDataSourceService>()
            .DeleteConnectorDataAsync(Connector, allowReimport: true))).Success.Should().BeTrue();
        await SyncAsync(from: Old.AddDays(-1));

        (await DescribeAsync()).ReadsFrom.Should().BeNull();
        (await StoredAsync()).Should().OnlyHaveUniqueItems().And.Contain("pump bolus old");
    }

    /// <summary>
    /// A pull of a changed dose left there would store it beside the one that is read again, and one of the last day is sent
    /// again. An older unchanged one stays, since it would not come back.
    /// </summary>
    [Theory]
    [InlineData(170, true, true)]
    [InlineData(2, false, true)]
    [InlineData(30, false, false)]
    [InlineData(170, false, false)]
    public async Task A_dose_that_Nightscout_holds_is_taken_back_there_when_it_would_be_there_twice(int hoursAgo, bool changed, bool takenBack)
    {
        // The dose is eight hours into the day of the account.
        _days.Clear();
        _days.Add(DateTime.UtcNow.AddHours(-hoursAgo - 8));
        await using var nightscout = new WireRecordingServer("[]");
        await ConfigureAsync(GlookoReadMode.V3);
        await SyncAsync();
        await InScopeAsync(async services =>
        {
            var configurations = services.GetRequiredService<IConnectorConfigurationService>();
            await configurations.SaveConfigurationAsync("nightscout", JsonSerializer.SerializeToDocument(
                new { enabled = true, url = nightscout.Url, writeBackEnabled = true }));
            await configurations.SaveSecretsAsync("nightscout", new() { ["apiSecret"] = TestApiSecret }, null, null);
            return true;
        });
        string key;
        Guid row;
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            var bolus = await db.Boluses.SingleAsync(dose => dose.Insulin == 4);
            if (changed)
                bolus.EditedFields = [nameof(Bolus.Insulin)];
            await db.SaveChangesAsync();
            (key, row) = (bolus.LegacyId!, bolus.Id);
        }

        await InScopeAsync(async services =>
        {
            await services.GetRequiredService<IWriteBackSentRecords>().RecordSentAsync(
                [new WriteBackSentRecord(key, null, [WriteBackFingerprint.Of(new Treatment { Id = key, Insulin = 1 })])]);
            return true;
        });

        await ChangeToAsync(GlookoReadMode.Ssv2);

        nightscout.Received.Any(request =>
                request.StartsWith("DELETE", StringComparison.Ordinal) && request.Contains(row.ToString(), StringComparison.Ordinal))
            .Should().Be(takenBack);

        // A pull of a document that stayed is one dose with the record that is read again.
        await SyncAsync();
        if (!takenBack)
        {
            var at = _days[0].AddHours(8);
            await InScopeAsync(async services =>
            {
                using var pull = NightscoutPull.Begin();
                return await services.GetRequiredService<IConnectorPublisher>().Treatments.PublishTreatmentsAsync(
                    [new Treatment
                    {
                        Id = key, EventType = "Meal Bolus", Insulin = 4, Carbs = 45, CreatedAt = Iso(at), Mills = at.ToMills(),
                        DataSource = DataSources.NightscoutConnector,
                    }],
                    DataSources.NightscoutConnector, WriteOrigin.Backfill);
            });
        }

        using var person = AuthTestHelpers.CreateBearerClient(
            Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, Fixture.OwnerSubjectId));
        JsonNode.Parse(await person.GetStringAsync("/api/v4/insulin/boluses"))!["data"]!.AsArray()
            .Count(dose => dose!["insulin"]!.GetValue<double>() == 4).Should().Be(1);
        await InScopeAsync(services => services.GetRequiredService<IConnectorConfigurationService>().DeleteConfigurationAsync("nightscout"));
    }

    [Fact]
    public async Task Only_a_person_who_may_change_the_settings_can_preview_or_confirm_a_change()
    {
        await ConfigureAsync(GlookoReadMode.V3);
        using var reader = await CreateScopedApiClientAsync(Nocturne.Core.Models.Authorization.Scope.ConnectorsRead);
        using var owner = AuthTestHelpers.CreateBearerClient(
            Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, Fixture.OwnerSubjectId));

        const string mode = "/api/v4/connectors/glooko/mode";
        var answer = await owner.PostAsJsonAsync($"{mode}/describe", new { useSsv2Sync = true });
        var described = await answer.Content.ReadFromJsonAsync<JsonNode>();
        described!["asked"]!.GetValue<string>().Should().Be("ssv2");
        described["inUse"]!.GetValue<string>().Should().Be("v3");
        (await reader.GetFromJsonAsync<JsonNode>(mode))!["asked"]!.GetValue<string>().Should().Be("v3");
        (await owner.PostAsJsonAsync($"{mode}/describe", new { email = "user@example.com" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await owner.PostAsJsonAsync($"{mode}/confirm", new { mode = "v3" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var outcome = await owner.PostAsJsonAsync($"{mode}/confirm", new { mode = "v3", types = new[] { "ManualBG" } });
        (await outcome.Content.ReadFromJsonAsync<JsonNode>())!["outcome"]!.GetValue<string>().Should().Be("not_waiting");
        (await reader.PostAsJsonAsync($"{mode}/describe", new { useSsv2Sync = true })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await reader.PostAsJsonAsync($"{mode}/confirm", new { mode = "ssv2", types = Array.Empty<string>() })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
