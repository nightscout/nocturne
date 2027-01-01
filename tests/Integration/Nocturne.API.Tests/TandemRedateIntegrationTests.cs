using Nocturne.Core.Contracts.Treatments;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Web;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.ConnectorPublishing;
using Nocturne.API.Services.Connectors.Tandem;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Tandem.Configurations;
using Nocturne.Connectors.Tandem.Models;
using Nocturne.Connectors.Tandem.Services;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Connectors;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// Two pumps in New York. The first was not moved when daylight saving ended, and was set back an hour
/// on 2026-11-03: a sync that did not read the set stored the hour before it an hour late, so the basal
/// span before the set ran past the one after it. The second had its date set a month ahead on
/// 2026-11-03 and back again five hours later: a sync that did not read the sets stored that stretch a
/// month ahead, beside one pump snapshot without an id per sync. The third had its date set 64 days
/// ahead on 2026-10-28 and back on 2026-11-01, as the hosted pump did: the log is read by pump date and
/// holds about two sequence numbers in five. The re-date reads the log again with the sets and moves the
/// stored rows in place.
/// </summary>
[Collection(ApiIntegrationShards.Eight)]
[Trait("Category", "Integration")]
public class TandemRedateIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Source = "tconnectsync-connector";

    private static readonly TandemPumpLogJson Logs = new(sequenceGroup: 7);

    private const string PumpAssignment = "redate-assignment";

    private static readonly string PumperJson = TandemPumpLogJson.Pumper(PumpAssignment, "2026-11-03T10:30:00", "2026-11-03T06:00:00", "2026-11-03T10:30:00");

    private static readonly string AheadPumperJson = TandemPumpLogJson.Pumper(PumpAssignment, "2026-12-04T08:00:00", "2026-11-03T06:00:00", "2026-12-04T08:00:00");

    private static readonly string ClockChange = Logs.Event(13, 104, "2026-11-03T09:00:00",
        """{"timePrior": 32400000, "timeAfter": 28800000, "rawRtcTime": 0}""");

    private static readonly string[] Events =
    [
        Logs.DailyBasal(99, "2026-11-03T06:00:00"),
        Logs.Basal(100, "2026-11-03T07:00:00"),
        Logs.Cgm(101, "2026-11-03T07:01:31", "2026-11-03T07:01:28", 140),
        Logs.Basal(102, "2026-11-03T08:30:00"),
        Logs.Event(33, 103, "2026-11-03T08:40:00", """{"insulinVolume": 180, "v2Volume": 0}"""),
        Logs.Basal(105, "2026-11-03T08:10:00"),
        Logs.Cgm(106, "2026-11-03T08:11:31", "2026-11-03T08:11:28", 150),
        Logs.Basal(107, "2026-11-03T09:00:00"),
        Logs.Basal(108, "2026-11-03T10:00:00"),
    ];

    private static readonly string[] DateSets =
    [
        Logs.Event(14, 302, "2026-11-03T07:30:00", """{"datePrior": 6881, "dateAfter": 6912}"""),
        Logs.Event(14, 306, "2026-12-04T08:00:00", """{"datePrior": 6912, "dateAfter": 6881}"""),
    ];

    private static readonly string[] AheadEvents =
    [
        Logs.DailyBasal(300, "2026-11-03T06:00:00"),
        Logs.Basal(301, "2026-11-03T07:00:00"),
        Logs.Basal(303, "2026-12-04T07:40:00"),
        Logs.Cgm(304, "2026-12-04T07:41:31", "2026-12-04T07:41:28", 150),
        Logs.DailyBasal(305, "2026-12-04T07:50:00"),
        Logs.Basal(307, "2026-11-03T08:01:00"),
        Logs.Basal(308, "2026-11-03T09:00:00"),
    ];

    private static readonly string StrayCgm = Logs.Cgm(320, "2026-11-03T10:00:31", "2026-11-03T10:00:28", 160);

    private static readonly string SixtyFourDaysPumperJson = TandemPumpLogJson.Pumper(PumpAssignment, "2027-01-04T20:00:00", "2026-10-28T00:00:00", "2027-01-04T20:00:00");

    private static readonly string[] SixtyFourDaySets =
    [
        Logs.Event(14, 251212, "2026-10-28T21:53:10", DateSet(new DateOnly(2026, 10, 28), new DateOnly(2026, 12, 31))),
        Logs.Event(13, 251213, "2026-12-31T21:53:28", TimeSet(new TimeSpan(0, 21, 53, 28, 75), new TimeSpan(21, 51, 0))),
        Logs.Event(14, 265385, "2027-01-04T19:52:00", DateSet(new DateOnly(2027, 1, 4), new DateOnly(2026, 11, 1))),
        Logs.Event(13, 265386, "2026-11-01T19:52:00", TimeSet(new TimeSpan(19, 52, 0), new TimeSpan(0, 18, 55, 5, 73))),
    ];

    private static readonly string[] SixtyFourDayEvents =
    [
        Logs.Basal(236029, "2026-10-28T20:00:00"),
        Logs.Cgm(251197, "2026-10-28T21:51:31", "2026-10-28T21:51:28", 120),
        Logs.Basal(251230, "2026-12-31T21:56:00"),
        Logs.Cgm(251240, "2026-12-31T22:01:31", "2026-12-31T22:01:28", 140),
        Logs.Cgm(265374, "2027-01-04T19:48:31", "2027-01-04T19:48:28", 150),
        Logs.Basal(265389, "2026-11-01T18:56:00"),
        Logs.Cgm(265409, "2026-11-01T19:05:31", "2026-11-01T19:05:28", 130),
        Logs.Basal(391600, "2026-12-04T06:00:00"),
    ];

    private static readonly FakeTimeProvider AfterTheSixtyFourDays = new(new DateTimeOffset(2027, 1, 10, 0, 0, 0, TimeSpan.Zero));
    private static readonly FakeTimeProvider OnTheDryRunDay = new(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));

    private static readonly DateOnly From = new(2026, 11, 2);
    private static readonly DateOnly To = new(2026, 11, 4);

    private static readonly FakeTimeProvider AfterTheBlock = new(new DateTimeOffset(2026, 12, 10, 0, 0, 0, TimeSpan.Zero));
    private static readonly FakeTimeProvider BeforeTheBlock = new(new DateTimeOffset(2026, 11, 10, 12, 0, 0, TimeSpan.Zero));

    private readonly TandemConnectorConfiguration _config = new()
    {
        Email = "email@example.com",
        Password = "password",
        Region = "US",
        PumpSerialNumber = "11111111",
        TimeZoneId = "America/New_York",
    };

    private static string DateSet(DateOnly prior, DateOnly after) =>
        $$"""{"datePrior": {{prior.DayNumber - DateOnly.FromDateTime(TandemPumpLogJson.TandemEpoch).DayNumber}}, "dateAfter": {{after.DayNumber - DateOnly.FromDateTime(TandemPumpLogJson.TandemEpoch).DayNumber}}}""";

    private static string TimeSet(TimeSpan prior, TimeSpan after) =>
        $$"""{"timePrior": {{(long)prior.TotalMilliseconds}}, "timeAfter": {{(long)after.TotalMilliseconds}}}""";


    private static string SetBackLog(bool withClockChange) => TandemPumpLogJson.PumpLogs(Events, withClockChange ? [ClockChange] : []);

    private static DateTime Utc(int hour, int minute, int second = 0) =>
        new(2026, 11, 3, hour, minute, second, DateTimeKind.Utc);

    private AsyncServiceScope OpenScope() => TenantJobScope.Open(
        Fixture.Services,
        new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false),
        "test:tandem-redate");

    private static TandemConnectorService Connector(
        HttpMessageHandler source, TimeProvider? clock = null, IConnectorPublisher? publisher = null) =>
        new(
            new HttpClient(source),
            new ConnectorServerResolver<TandemConnectorConfiguration>(null, null, null),
            NullLogger<TandemConnectorService>.Instance,
            Mock.Of<IRetryDelayStrategy>(),
            new SignedInTokens(),
            clock ?? TimeProvider.System,
            publisher);

    /// <summary>Stores <paramref name="pumpLogs"/> as a sync that read no clock change did: every time in the zone.</summary>
    private Task SyncAsync(
        string pumpLogs, string pumper, DateOnly from, DateOnly to, TimeProvider? clock = null, DateTime? recorrectFrom = null) =>
        SyncAsync(new TandemSource(pumper, pumpLogs), from, to, clock, recorrectFrom: recorrectFrom);

    private async Task SyncAsync(
        HttpMessageHandler source, DateOnly from, DateOnly to, TimeProvider? clock = null, List<DeviceStatus>? statuses = null,
        InMemoryConnectorStateStore? state = null, DateTime? recorrectFrom = null)
    {
        await using var scope = OpenScope();
        var store = scope.ServiceProvider.GetRequiredService<IConnectorPublisher>();
        var publisher = new Mock<IConnectorPublisher>();
        publisher.Setup(p => p.IsAvailable).Returns(true);
        // The server reads the sync's clock too, as it refuses a reading dated a day past its own (FutureDatedReadings).
        publisher.Setup(p => p.Glucose).Returns(clock is null
            ? store.Glucose
            : ActivatorUtilities.CreateInstance<GlucosePublisher>(scope.ServiceProvider, clock));
        publisher.Setup(p => p.Treatments).Returns(store.Treatments);
        publisher.Setup(p => p.Device).Returns(statuses is null ? store.Device : new StatusCopies(store.Device, statuses));
        publisher.Setup(p => p.Metadata).Returns(store.Metadata);
        publisher.Setup(p => p.State).Returns(state ?? new InMemoryConnectorStateStore());

        var result = await Connector(source, clock, publisher.Object).SyncDataAsync(
            recorrectFrom is { } start
                ? SyncRequest.Recorrection(start, to.ToDateTime(TimeOnly.MinValue))
                : new SyncRequest { From = from.ToDateTime(TimeOnly.MinValue), To = to.ToDateTime(TimeOnly.MinValue) },
            _config, CancellationToken.None);
        result.Success.Should().BeTrue();
    }

    private Task SyncWithoutTheSetAsync() => SyncAsync(SetBackLog(withClockChange: false), PumperJson, From, To);

    /// <summary>
    /// Stores the month-ahead log as a sync that did not read the date sets did, with three snapshots
    /// without an id at the time it gave the newest status, and <paramref name="stray"/> after a gap.
    /// </summary>
    /// <param name="stray">Whether the log holds the stray reading.</param>
    /// <param name="statuses">Given the statuses the sync wrote.</param>
    private async Task SyncTheBlockAheadAsync(bool stray = false, List<DeviceStatus>? statuses = null)
    {
        await SyncAsync(
            new TandemSource(AheadPumperJson, TandemPumpLogJson.PumpLogs([.. AheadEvents, .. stray ? [StrayCgm] : Array.Empty<string>()], [])),
            new DateOnly(2026, 11, 2), new DateOnly(2026, 12, 6), AfterTheBlock, statuses);

        await using var scope = OpenScope();
        var snapshots = scope.ServiceProvider.GetRequiredService<IPumpSnapshotRepository>();
        for (var i = 0; i < 3; i++)
            await snapshots.CreateAsync(
                new PumpSnapshot
                {
                    Timestamp = new DateTime(2026, 12, 4, 12, 50, 0, DateTimeKind.Utc),
                    UtcOffset = -300,
                    DataSource = Source,
                },
                WriteOrigin.Backfill);
    }

    private static string AheadLog(bool stray = false) =>
        TandemPumpLogJson.PumpLogs([.. AheadEvents, .. stray ? [StrayCgm] : Array.Empty<string>(), .. DateSets], DateSets);

    private async Task<TandemRedateOutcome> RunRedateAsync(
        TandemRedateOptions options,
        string? pumpLogs = null,
        string? pumper = null,
        TimeProvider? clock = null,
        Func<ITempBasalRepository, ITempBasalRepository>? tempBasals = null,
        HttpMessageHandler? source = null,
        IConnectorPublisher? publisher = null,
        ITreatmentService? treatments = null,
        CancellationToken stop = default)
    {
        await using var scope = OpenScope();
        var services = scope.ServiceProvider;
        var configurations = new Mock<IConnectorConfigurationLoader<TandemConnectorConfiguration>>();
        configurations.Setup(c => c.LoadForTenantAsync(It.IsAny<CancellationToken>())).ReturnsAsync(_config);
        var basals = services.GetRequiredService<ITempBasalRepository>();

        var redate = new TandemRedate(
            Connector(source ?? new TandemSource(pumper ?? PumperJson, pumpLogs ?? SetBackLog(withClockChange: true)), clock, publisher),
            configurations.Object,
            services.GetRequiredService<ISensorGlucoseRepository>(),
            services.GetRequiredService<IBolusRepository>(),
            services.GetRequiredService<ICarbIntakeRepository>(),
            services.GetRequiredService<IBolusCalculationRepository>(),
            tempBasals?.Invoke(basals) ?? basals,
            services.GetRequiredService<IDeviceEventRepository>(),
            services.GetRequiredService<IPumpSnapshotRepository>(),
            services.GetRequiredService<ISystemEventRepository>(),
            services.GetRequiredService<IStateSpanRepository>(),
            services.GetRequiredService<IDeletionAttribution>(),
            services.GetRequiredService<MutationAuditHorizon>(),
            services.GetRequiredService<IBasalRateResolver>(),
            treatments ?? services.GetRequiredService<ITreatmentService>(),
            clock ?? TimeProvider.System);

        var outcome = await redate.RunAsync(
            options, window => Output.WriteLine($"Read pump dates {window.From} to {window.To}: {window.Events} events"),
            stop, CancellationToken.None);
        if (outcome.Report is { } report)
        {
            var writer = new StringWriter();
            TandemRedateCommand.Write(report, ApiIntegrationTestFixture.TenantSlug, writer);
            Output.WriteLine(writer.ToString());
        }

        Output.WriteLine(outcome.Problem ?? string.Empty);
        return outcome;
    }

    private async Task<TandemRedateReport> RedateAsync(bool apply)
    {
        var outcome = await RunRedateAsync(new TandemRedateOptions(null, From, To, apply));
        outcome.Problem.Should().BeNull();
        return outcome.Report!;
    }

    private async Task<TandemRedateReport> RedateTheBlockAsync(bool apply, bool stray = false)
    {
        var outcome = await RunRedateAsync(
            new TandemRedateOptions(null, null, null, apply), AheadLog(stray), AheadPumperJson, BeforeTheBlock);
        outcome.Problem.Should().BeNull();
        return outcome.Report!;
    }

    private sealed record StoredRow(
        Guid Id, string? LegacyId, string? PumpRecordId, DateTime At, DateTime? End, DateTime? DeletedAt, bool DeletedByUser,
        DateTime UpdatedAt);

    private async Task<List<StoredRow>> RowsAsync(string table)
    {
        var at = table == "temp_basals" ? "start_timestamp" : "\"timestamp\"";
        var end = table == "temp_basals" ? "end_timestamp" : "NULL::timestamptz";
        var record = table == "temp_basals" ? "pump_record_id" : "NULL::text";
        await using var connection = await OpenPostgresAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT id, legacy_id, {record}, {at}, {end}, deleted_at, deleted_by_user, sys_updated_at FROM {table} " +
            $"WHERE tenant_id = @tenant AND data_source = @source ORDER BY {at}, legacy_id, id";
        command.Parameters.AddWithValue("tenant", Fixture.TenantId);
        command.Parameters.AddWithValue("source", Source);

        var rows = new List<StoredRow>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            rows.Add(new StoredRow(
                reader.GetGuid(0),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.GetDateTime(3),
                reader.IsDBNull(4) ? null : reader.GetDateTime(4),
                reader.IsDBNull(5) ? null : reader.GetDateTime(5),
                reader.GetBoolean(6),
                reader.GetDateTime(7)));
        return rows;
    }

    private async Task<Dictionary<string, List<StoredRow>>> AllRowsAsync()
    {
        var tables = new Dictionary<string, List<StoredRow>>();
        foreach (var table in new[] { "temp_basals", "sensor_glucose", "device_events", "pump_snapshots" })
            tables[table] = await RowsAsync(table);
        return tables;
    }

    private async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = await OpenPostgresAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        (await command.ExecuteNonQueryAsync()).Should().BeGreaterThan(0);
    }

    /// <summary>How many temp basals of the tenant meet <paramref name="condition"/>, whatever source holds them.</summary>
    private async Task<long> CountBasalsAsync(string condition)
    {
        await using var connection = await OpenPostgresAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT count(*) FROM temp_basals WHERE tenant_id = @tenant AND {condition}";
        command.Parameters.AddWithValue("tenant", Fixture.TenantId);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>Empties the tenant's mutation audit log, which the fixture's cleanup between tests keeps.</summary>
    private async Task ClearAuditLogAsync()
    {
        await using var connection = await OpenPostgresAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM mutation_audit_log WHERE tenant_id = @tenant";
        command.Parameters.AddWithValue("tenant", Fixture.TenantId);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Deletes temp basal <paramref name="id"/> <paramref name="olderAgo"/> ago and stores a second
    /// tombstone of the same record, deleted <paramref name="newerAgo"/> ago, as a sync that re-created the
    /// record after a system sweep and a later delete leave. Returns the second tombstone's id.
    /// </summary>
    private async Task<Guid> TwoTombstonesAsync(Guid id, TimeSpan olderAgo, bool olderByUser, TimeSpan newerAgo, bool newerByUser)
    {
        var newer = Guid.CreateVersion7();
        await ExecuteAsync(
            "UPDATE temp_basals SET deleted_at = now() - @ago, deleted_by_user = @byUser WHERE id = @id",
            ("ago", olderAgo), ("byUser", olderByUser), ("id", id));
        await ExecuteAsync(
            """
            INSERT INTO temp_basals
            SELECT (jsonb_populate_record(NULL::temp_basals, to_jsonb(t)
                || jsonb_build_object('id', @newer, 'deleted_at', now() - @ago, 'deleted_by_user', @byUser))).*
            FROM temp_basals t WHERE t.id = @id
            """,
            ("newer", newer), ("ago", newerAgo), ("byUser", newerByUser), ("id", id));
        return newer;
    }

    private Task DeleteAsync(string table, Guid id, bool byUser) =>
        ExecuteAsync($"UPDATE {table} SET deleted_at = now(), deleted_by_user = @byUser WHERE id = @id",
            ("byUser", byUser), ("id", id));

    private static TandemRedateTable Table(TandemRedateReport report, string table) =>
        report.Tables.Single(t => t.Table == table);

    [Theory]
    [InlineData("redate-assignment", "tandem_basal_7-")]
    [InlineData("another-assignment", "tandem_basal_1111111.7-")]
    public async Task A_redate_finds_the_rows_stored_under_the_keys_the_pump_writes(string bareKeyOwner, string keyStart)
    {
        var state = new InMemoryConnectorStateStore();
        state.Vendor[BareKeyOwner.StateKey] = JsonValue.Create(bareKeyOwner)!;
        await SyncAsync(new TandemSource(PumperJson, SetBackLog(withClockChange: false)), From, To, state: state);
        (await RowsAsync("temp_basals")).Should().OnlyContain(b => b.LegacyId!.StartsWith(keyStart));
        var publisher = new Mock<IConnectorPublisher>();
        publisher.Setup(p => p.IsAvailable).Returns(true);
        publisher.Setup(p => p.State).Returns(state);

        var outcome = await RunRedateAsync(
            new TandemRedateOptions(null, From, To, false), SetBackLog(withClockChange: false), publisher: publisher.Object);

        outcome.Problem.Should().BeNull();
        var basals = Table(outcome.Report!, "temp_basals");
        basals.Mapped.Should().BeGreaterThan(0);
        basals.Stored.Should().Be(basals.Mapped);
        basals.NotStored.Should().Be(0);
    }

    private static string ExerciseMode(long sequenceNumber, string pumpDateTime, int action) =>
        Logs.Event(229, sequenceNumber, pumpDateTime,
            $$"""{"currentUserMode": {{(action == 3 ? 2 : 0)}}, "previousUserMode": {{(action == 3 ? 0 : 2)}}, "requestedAction": {{action}}, "spareA3": 0, "sleepStartedByGui": 0, "activeSleepSchedule": [0], "spareB6": 0, "exerciseStoppedByTimer": 0, "exerciseChoice": 0, "exerciseTime": 0, "eatingSoonStoppedByTimer": 0}""");

    /// <summary>
    /// An exercise is stored under its start alone, so a re-date that reads its start and not its stop
    /// finds the row a sync stored with its end. The row keeps its length rather than losing its end.
    /// </summary>
    [Theory]
    [InlineData(false, 11, 45)]
    [InlineData(true, 10, 50)]
    public async Task A_redate_moves_a_stored_exercise_by_its_start_and_keeps_an_end_the_log_does_not_reach(
        bool logHoldsTheStop, int endHour, int endMinute)
    {
        await ExecuteAsync(
            """
            INSERT INTO state_spans (id, tenant_id, category, state, source, original_id, start_timestamp, end_timestamp)
            VALUES (@id, @tenant, 'Exercise', 'Exercise', @source, 'tandem_usermode_7-97', @start, @end)
            """,
            ("id", Guid.CreateVersion7()), ("tenant", Fixture.TenantId), ("source", Source),
            ("start", Utc(11, 30)), ("end", Utc(12, 45)));
        var log = TandemPumpLogJson.PumpLogs(
            [
                ExerciseMode(97, "2026-11-03T06:30:00", 3),
                .. logHoldsTheStop ? [ExerciseMode(98, "2026-11-03T06:50:00", 4)] : Array.Empty<string>(),
                .. Events,
            ],
            [ClockChange]);

        var outcome = await RunRedateAsync(new TandemRedateOptions(null, From, To, Apply: true), log);
        var again = await RunRedateAsync(new TandemRedateOptions(null, From, To, Apply: true), log);

        outcome.Problem.Should().BeNull();
        Table(outcome.Report!, "state_spans").Should().Match<TandemRedateTable>(t => t.Stored == 1 && t.Written == 1);
        Table(again.Report!, "state_spans").Should().Match<TandemRedateTable>(t => t.Changed == 0 && t.Written == 0);
        await using var connection = await OpenPostgresAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT start_timestamp, end_timestamp FROM state_spans WHERE tenant_id = @tenant AND original_id = 'tandem_usermode_7-97'";
        command.Parameters.AddWithValue("tenant", Fixture.TenantId);
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        (reader.GetDateTime(0), reader.GetDateTime(1)).Should().Be((Utc(10, 30), Utc(endHour, endMinute)));
    }

    [Theory]
    [InlineData("glooko-connector", "Exercise")]
    [InlineData(null, "Override")]
    public async Task A_redate_leaves_an_exercise_another_source_or_category_holds_and_counts_it(
        string? source, string category)
    {
        await ExecuteAsync(
            """
            INSERT INTO state_spans (id, tenant_id, category, state, source, original_id, start_timestamp, end_timestamp)
            VALUES (@id, @tenant, @category, 'Exercise', @source, 'tandem_usermode_7-97', @start, @end)
            """,
            ("id", Guid.CreateVersion7()), ("tenant", Fixture.TenantId), ("source", source ?? Source),
            ("category", category), ("start", Utc(11, 30)), ("end", Utc(12, 45)));
        var log = TandemPumpLogJson.PumpLogs([ExerciseMode(97, "2026-11-03T06:30:00", 3), .. Events], [ClockChange]);

        var outcome = await RunRedateAsync(new TandemRedateOptions(null, From, To, Apply: true), log);

        outcome.Problem.Should().BeNull();
        Table(outcome.Report!, "state_spans").Should().Match<TandemRedateTable>(
            t => t.HeldElsewhere == 1 && t.Stored == 0 && t.NotStored == 0 && t.Written == 0);
        await using var connection = await OpenPostgresAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT start_timestamp FROM state_spans WHERE tenant_id = @tenant AND original_id = 'tandem_usermode_7-97'";
        command.Parameters.AddWithValue("tenant", Fixture.TenantId);
        ((DateTime)(await command.ExecuteScalarAsync())!).Should().Be(Utc(11, 30));
    }

    [Fact]
    public async Task A_sync_without_the_set_stores_the_hour_before_it_late_and_overlapping()
    {
        await SyncWithoutTheSetAsync();

        var basals = await RowsAsync("temp_basals");
        basals.Select(b => (b.PumpRecordId, b.At, b.End)).Should().Equal(
            ("100", Utc(12, 0), Utc(13, 30)),
            ("105", Utc(13, 10), Utc(14, 0)),
            ("102", Utc(13, 30), null),
            ("107", Utc(14, 0), Utc(15, 0)),
            ("108", Utc(15, 0), Utc(15, 30)));
    }

    /// <summary>Upstream can hold a span a person edited, so each one the re-date moves or ends is sent.</summary>
    [Fact]
    public async Task What_a_redate_moves_or_ends_is_sent_upstream()
    {
        await SyncWithoutTheSetAsync();
        var before = await RowsAsync("temp_basals");
        var sent = new List<Guid>();
        var treatments = new Mock<ITreatmentService>();
        treatments.Setup(t => t.SendChangedByConnectorAsync(It.IsAny<IReadOnlyCollection<TempBasal>>()))
            .Callback((IReadOnlyCollection<TempBasal> rows) => sent.AddRange(rows.Select(row => row.Id))).Returns(Task.CompletedTask);

        (await RunRedateAsync(
            new TandemRedateOptions(null, From, To, Apply: true), AnHourLaterLog(), AnHourLaterPumperJson, treatments: treatments.Object))
            .Problem.Should().BeNull();

        var after = (await RowsAsync("temp_basals")).ToDictionary(row => row.Id);
        var (moved, ended) = (before.Where(row => after[row.Id].At != row.At).ToList(), before.Where(row => after[row.Id].At == row.At && after[row.Id].End != row.End).ToList());
        moved.Should().NotBeEmpty();
        ended.Should().NotBeEmpty();
        sent.Should().BeEquivalentTo(moved.Concat(ended).Select(row => row.Id));
    }

    /// <summary>
    /// As <see cref="What_a_redate_moves_or_ends_is_sent_upstream"/>. Whether upstream holds the span is for the service to
    /// find: the connector's own exercise is an activity, which is no treatment there.
    /// </summary>
    [Fact]
    public async Task A_redate_writes_state_spans_as_a_change_by_a_connector()
    {
        await ExecuteAsync(
            """
            INSERT INTO state_spans (id, tenant_id, category, state, source, original_id, start_timestamp, end_timestamp)
            VALUES (@id, @tenant, 'Exercise', 'Exercise', @source, 'tandem_usermode_7-97', @start, @end)
            """,
            ("id", Guid.CreateVersion7()), ("tenant", Fixture.TenantId), ("source", Source), ("start", Utc(11, 30)), ("end", Utc(12, 45)));
        var sent = new List<StateSpan?>();
        var treatments = new Mock<ITreatmentService>();
        treatments.Setup(t => t.ChangingSpansByConnectorAsync(It.IsAny<Func<Task<IReadOnlyList<StateSpan?>>>>()))
            .Returns(async (Func<Task<IReadOnlyList<StateSpan?>>> change) =>
            {
                var changed = await change();
                sent.AddRange(changed);
                return changed;
            });

        (await RunRedateAsync(
            new TandemRedateOptions(null, From, To, Apply: true),
            TandemPumpLogJson.PumpLogs([ExerciseMode(97, "2026-11-03T06:30:00", 3), .. Events], [ClockChange]), treatments: treatments.Object))
            .Problem.Should().BeNull();

        sent.Should().ContainSingle().Which!.StartTimestamp.Should().Be(Utc(10, 30));
    }

    private static readonly string[] BolusBeforeTheSet =
    [
        Logs.Basal(100, "2026-11-03T07:00:00"),
        Logs.Event(64, 101, "2026-11-03T08:00:00",
            """{"bolusId": 50, "bolusType": 3, "correctionBolusIncluded": 0, "carbAmount": 20, "bg": 120, "iob": 0, "carbRatio": 0}"""),
        Logs.Event(20, 102, "2026-11-03T08:00:30",
            """{"completionStatus": 3, "bolusId": 50, "iob": 2, "insulinDelivered": 2, "insulinRequested": 2}"""),
        Logs.Basal(105, "2026-11-03T08:10:00"),
        Logs.Basal(107, "2026-11-03T09:00:00"),
        Logs.Basal(108, "2026-11-03T10:00:00"),
    ];

    [Fact]
    public async Task A_sync_that_reads_the_set_moves_the_temp_basal_and_bolus_calculation_stored_before_it_and_leaves_a_zone_only_difference()
    {
        await SyncAsync(TandemPumpLogJson.PumpLogs(BolusBeforeTheSet, []), PumperJson, From, To);
        (await RowsAsync("bolus_calculations")).Should().ContainSingle().Which.At.Should().Be(Utc(13, 0, 30));
        var offTheZone = (await RowsAsync("temp_basals")).Single(b => b.PumpRecordId == "108");
        await ExecuteAsync("UPDATE temp_basals SET start_timestamp = @at WHERE id = @id", ("at", Utc(15, 5)), ("id", offTheZone.Id));
        var before = await AllRowsAsync();

        await SyncAsync(TandemPumpLogJson.PumpLogs(BolusBeforeTheSet, [ClockChange]), PumperJson, From, To);

        var basals = await RowsAsync("temp_basals");
        basals.Select(b => b.Id).Should().BeEquivalentTo(before["temp_basals"].Select(b => b.Id));
        basals.Should().AllSatisfy(b => b.DeletedAt.Should().BeNull());
        basals.Select(b => (b.PumpRecordId, b.At, b.End)).Should().Equal(
            ("100", Utc(11, 0), Utc(13, 10)),
            ("105", Utc(13, 10), Utc(14, 0)),
            ("107", Utc(14, 0), Utc(15, 0)),
            ("108", Utc(15, 5), Utc(15, 30)));
        (await RowsAsync("bolus_calculations")).Should().ContainSingle()
            .Which.Should().Match<StoredRow>(c => c.DeletedAt == null && c.At == Utc(12, 0, 30));
    }

    [Fact]
    public async Task A_bounded_resync_over_a_redated_block_soft_deletes_no_span_it_did_not_fetch()
    {
        await SyncTheBlockAheadAsync();
        await RedateTheBlockAsync(apply: true);
        var redated = await RowsAsync("temp_basals");
        redated.Select(b => b.PumpRecordId).Should().Equal("301", "303", "307", "308");

        await SyncAsync(
            new ByPumpDate(AheadPumperJson, [.. AheadEvents, .. DateSets], DateSets),
            new DateOnly(2026, 11, 2), new DateOnly(2026, 11, 4), AfterTheBlock);

        (await RowsAsync("temp_basals")).Should().BeEquivalentTo(redated, options => options.Excluding(b => b.UpdatedAt));
    }

    private static readonly TimeSpan LondonFromNewYork = TimeSpan.FromHours(-5);

    private async Task<Dictionary<string, List<StoredRow>>> StoredUnderNewYorkAsync()
    {
        _config.TimeZoneId = "America/New_York";
        await SyncAsync(TandemPumpLogJson.PumpLogs(BolusBeforeTheSet, []), PumperJson, From, To);
        var rows = await AllRowsAsync();
        rows["bolus_calculations"] = await RowsAsync("bolus_calculations");
        rows["boluses"] = await RowsAsync("boluses");
        _config.TimeZoneId = "Europe/London";
        return rows;
    }

    [Fact]
    public async Task A_recorrection_moves_every_stored_temp_basal_bolus_calculation_and_bolus_by_the_same_amount_and_a_second_run_writes_nothing()
    {
        var before = await StoredUnderNewYorkAsync();
        before["temp_basals"].Should().NotBeEmpty();
        before["bolus_calculations"].Should().ContainSingle();
        before["boluses"].Should().NotBeEmpty();

        await SyncAsync(TandemPumpLogJson.PumpLogs(BolusBeforeTheSet, []), PumperJson, From, To, recorrectFrom: Utc(0, 0));

        foreach (var table in new[] { "temp_basals", "bolus_calculations", "boluses" })
        {
            var after = await RowsAsync(table);
            after.Select(r => r.Id).Should().BeEquivalentTo(before[table].Select(r => r.Id));
            after.Should().AllSatisfy(r => r.DeletedAt.Should().BeNull());
            foreach (var row in after)
                row.At.Should().Be(before[table].Single(b => b.Id == row.Id).At + LondonFromNewYork, table);
        }

        var settled = new Dictionary<string, List<StoredRow>>();
        foreach (var table in new[] { "temp_basals", "bolus_calculations", "boluses" })
            settled[table] = await RowsAsync(table);

        await SyncAsync(TandemPumpLogJson.PumpLogs(BolusBeforeTheSet, []), PumperJson, From, To, recorrectFrom: Utc(0, 0));

        foreach (var (table, rows) in settled)
            (await RowsAsync(table)).Should().BeEquivalentTo(
                rows, options => table == "boluses" ? options.Excluding(r => r.UpdatedAt) : options, table);
    }

    [Fact]
    public async Task A_recorrection_whose_window_starts_inside_a_stored_span_moves_it_and_soft_deletes_no_span()
    {
        var before = await StoredUnderNewYorkAsync();

        await SyncAsync(TandemPumpLogJson.PumpLogs(BolusBeforeTheSet, []), PumperJson, From, To, recorrectFrom: Utc(7, 30));

        var after = await RowsAsync("temp_basals");
        after.Select(r => r.Id).Should().BeEquivalentTo(before["temp_basals"].Select(r => r.Id));
        after.Should().AllSatisfy(r => r.DeletedAt.Should().BeNull());
        after.Select(r => (r.PumpRecordId, r.At)).Should().BeEquivalentTo(
            before["temp_basals"].Select(r => (r.PumpRecordId, r.At + LondonFromNewYork)));
    }

    [Fact]
    public async Task A_recorrection_keeps_the_length_of_the_span_the_fetch_could_not_close()
    {
        var before = await StoredUnderNewYorkAsync();
        var open = before["temp_basals"].OrderBy(r => r.At).Last();

        await SyncAsync(TandemPumpLogJson.PumpLogs(BolusBeforeTheSet, []), PumperJson, From, To, recorrectFrom: Utc(0, 0));

        var after = (await RowsAsync("temp_basals")).Single(r => r.Id == open.Id);
        after.At.Should().Be(open.At + LondonFromNewYork);
        (after.End - after.At).Should().Be(open.End - open.At);
    }

    [Fact]
    public async Task The_newest_span_keeps_its_length_when_the_zone_moves_later()
    {
        _config.TimeZoneId = "Europe/London";
        await SyncAsync(TandemPumpLogJson.PumpLogs(BolusBeforeTheSet, []), PumperJson, From, To);
        var stored = (await RowsAsync("temp_basals")).Single(b => b.PumpRecordId == "108");
        _config.TimeZoneId = "America/New_York";

        await SyncAsync(TandemPumpLogJson.PumpLogs(BolusBeforeTheSet, []), PumperJson, From, To, recorrectFrom: Utc(0, 0));

        var newest = (await RowsAsync("temp_basals")).Single(b => b.PumpRecordId == "108");
        newest.At.Should().Be(Utc(15, 0));
        (newest.End - newest.At).Should().Be(stored.End - stored.At);
        var settled = await RowsAsync("temp_basals");

        await SyncAsync(TandemPumpLogJson.PumpLogs(BolusBeforeTheSet, []), PumperJson, From, To, recorrectFrom: Utc(0, 0));

        (await RowsAsync("temp_basals")).Should().BeEquivalentTo(settled);
    }

    [Fact]
    public async Task A_rezone_keeps_the_length_of_the_span_the_log_does_not_close()
    {
        var before = await StoredUnderNewYorkAsync();
        var open = before["temp_basals"].OrderBy(r => r.At).Last();
        var length = TimeSpan.FromMinutes(10);
        await ExecuteAsync("UPDATE temp_basals SET end_timestamp = @end WHERE id = @id", ("end", open.At + length), ("id", open.Id));

        var outcome = await RunRedateAsync(
            new TandemRedateOptions(null, From, To, Apply: true, Rezone: true), TandemPumpLogJson.PumpLogs(BolusBeforeTheSet, []));

        outcome.Problem.Should().BeNull();
        var after = (await RowsAsync("temp_basals")).Single(r => r.Id == open.Id);
        after.At.Should().Be(open.At + LondonFromNewYork);
        (after.End - after.At).Should().Be(length);
    }

    [Fact]
    public async Task A_bolus_and_its_calculation_that_leave_the_window_move_together()
    {
        await SyncAsync(TandemPumpLogJson.PumpLogs(BolusBeforeTheSet, []), PumperJson, From, To);
        (await RowsAsync("boluses")).Single().At.Should().Be(Utc(13, 0, 30));
        (await RowsAsync("bolus_calculations")).Single().At.Should().Be(Utc(13, 0, 30));
        _config.TimeZoneId = "Asia/Tokyo";

        await SyncAsync(TandemPumpLogJson.PumpLogs(BolusBeforeTheSet, []), PumperJson, From, To, recorrectFrom: Utc(0, 0));

        (await RowsAsync("boluses")).Single().At.Should().Be(Utc(13, 0, 30).AddHours(-14));
        (await RowsAsync("bolus_calculations")).Single().At.Should().Be(Utc(13, 0, 30).AddHours(-14));
    }

    private static readonly string[] FirstDaily = [Logs.DailyBasal(99, "2026-11-03T06:00:00"), .. BolusBeforeTheSet];
    private static readonly string[] BothDaily = [.. FirstDaily, Logs.DailyBasal(120, "2026-11-03T10:10:00")];

    private async Task<Dictionary<Guid, string?>> ClocksAsync()
    {
        await using var connection = await OpenPostgresAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, clock FROM pump_snapshots WHERE tenant_id = @tenant AND data_source = @source";
        command.Parameters.AddWithValue("tenant", Fixture.TenantId);
        command.Parameters.AddWithValue("source", Source);
        var clocks = new Dictionary<Guid, string?>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            clocks[reader.GetGuid(0)] = reader.IsDBNull(1) ? null : reader.GetString(1);
        return clocks;
    }

    [Fact]
    public async Task A_recorrection_moves_every_stored_daily_status_with_its_clock_and_a_second_run_changes_nothing()
    {
        await SyncAsync(TandemPumpLogJson.PumpLogs(FirstDaily, []), PumperJson, From, To);
        await SyncAsync(TandemPumpLogJson.PumpLogs(BothDaily, []), PumperJson, From, To);
        _config.TimeZoneId = "Europe/London";

        await SyncAsync(TandemPumpLogJson.PumpLogs(BothDaily, []), PumperJson, From, To, recorrectFrom: Utc(0, 0));

        var moved = await RowsAsync("pump_snapshots");
        moved.Select(r => r.At).Should().Equal(Utc(6, 0), Utc(10, 10));
        var clocks = await ClocksAsync();
        clocks.Values.Select(c => c!.Substring(0, 16)).Should().BeEquivalentTo("2026-11-03T06:00", "2026-11-03T10:10");
        var settled = await RowsAsync("pump_snapshots");

        await SyncAsync(TandemPumpLogJson.PumpLogs(BothDaily, []), PumperJson, From, To, recorrectFrom: Utc(0, 0));

        (await RowsAsync("pump_snapshots")).Should().BeEquivalentTo(settled);
        (await ClocksAsync()).Should().BeEquivalentTo(clocks);
    }

    [Fact]
    public async Task A_recorrection_moves_a_snapshot_stored_under_the_id_without_the_pump_in_place_and_adds_no_row_for_an_older_daily_event()
    {
        await SyncAsync(TandemPumpLogJson.PumpLogs(FirstDaily, []), PumperJson, From, To);
        await SyncAsync(TandemPumpLogJson.PumpLogs(BothDaily, []), PumperJson, From, To);
        var older = (await RowsAsync("pump_snapshots")).Single(r => r.At == Utc(11, 0));
        var withoutPump = older.LegacyId!.Replace("redate-assignment_", "", StringComparison.Ordinal);
        await ExecuteAsync("UPDATE pump_snapshots SET legacy_id = @legacyId WHERE id = @id",
            ("legacyId", withoutPump), ("id", older.Id));
        _config.TimeZoneId = "Europe/London";

        await SyncAsync(TandemPumpLogJson.PumpLogs(BothDaily, []), PumperJson, From, To, recorrectFrom: Utc(0, 0));

        var rows = await RowsAsync("pump_snapshots");
        rows.Should().HaveCount(2);
        rows.Single(r => r.Id == older.Id).Should().Match<StoredRow>(r => r.LegacyId == withoutPump && r.At == Utc(6, 0));
    }

    private static readonly string[] AcrossTheWindowsEdge =
    [
        Logs.Basal(500, "2026-11-02T22:00:00"),
        Logs.Basal(501, "2026-11-03T07:00:00"),
        Logs.Basal(502, "2026-11-03T08:00:00"),
        Logs.Basal(503, "2026-11-03T09:00:00"),
    ];

    private static readonly string EarlierPumperJson = TandemPumpLogJson.Pumper(
        PumpAssignment, "2026-11-03T10:30:00", "2026-11-01T00:00:00", "2026-11-03T10:30:00");

    [Fact]
    public async Task A_recorrection_that_carries_a_span_over_the_windows_edge_moves_it_and_deletes_none()
    {
        var logs = TandemPumpLogJson.PumpLogs(AcrossTheWindowsEdge, []);
        _config.TimeZoneId = "America/New_York";
        await SyncAsync(logs, EarlierPumperJson, From.AddDays(1), To);
        var before = await RowsAsync("temp_basals");
        before.Select(b => b.PumpRecordId).Should().Contain("500");
        _config.TimeZoneId = "Europe/London";

        await SyncAsync(logs, EarlierPumperJson, From.AddDays(1), To, recorrectFrom: Utc(0, 0));

        var after = await RowsAsync("temp_basals");
        after.Select(b => b.Id).Should().BeEquivalentTo(before.Select(b => b.Id));
        after.Should().AllSatisfy(b => b.DeletedAt.Should().BeNull());
        var edge = after.Single(b => b.PumpRecordId == "500");
        edge.At.Should().Be(before.Single(b => b.PumpRecordId == "500").At + LondonFromNewYork);
        edge.At.Should().BeBefore(Utc(0, 0));
    }

    [Fact]
    public async Task An_ordinary_ranged_sync_does_not_move_the_stored_temp_basals_or_bolus_calculations()
    {
        var before = await StoredUnderNewYorkAsync();

        await SyncAsync(TandemPumpLogJson.PumpLogs(BolusBeforeTheSet, []), PumperJson, From, To);

        (await RowsAsync("temp_basals")).Select(r => (r.Id, r.At)).Should().BeEquivalentTo(before["temp_basals"].Select(r => (r.Id, r.At)));
        (await RowsAsync("bolus_calculations")).Select(r => (r.Id, r.At)).Should().BeEquivalentTo(before["bolus_calculations"].Select(r => (r.Id, r.At)));
    }

    private static string HourlyBasals(IEnumerable<int> hours) => TandemPumpLogJson.PumpLogs(
        hours.Select(hour => Logs.Basal(700 + hour, $"2026-11-03T{hour:00}:00:00")), []);

    private static readonly string HourlyPumperJson = TandemPumpLogJson.Pumper(
        PumpAssignment, "2026-11-03T19:30:00", "2026-11-03T00:00:00", "2026-11-03T19:30:00");

    /// <summary>
    /// An ordinary sync after a zone change deletes no stored span outside the sequence numbers it read, whose
    /// old times lie among the new ones, and still deletes the one it read past and did not find.
    /// </summary>
    [Theory]
    [InlineData("America/New_York", "Europe/London", 10, 19)]
    [InlineData("Europe/London", "America/New_York", 5, 14)]
    public async Task An_ordinary_sync_after_a_zone_change_deletes_only_the_span_missing_among_those_it_read(
        string before, string after, int first, int last)
    {
        _config.TimeZoneId = before;
        await SyncAsync(HourlyBasals(Enumerable.Range(0, 20)), HourlyPumperJson, From, To);
        (await RowsAsync("temp_basals")).Should().HaveCount(20);
        _config.TimeZoneId = after;

        await SyncAsync(
            HourlyBasals(Enumerable.Range(first, last - first + 1).Where(hour => hour != 12)), HourlyPumperJson, From, To);

        var rows = await RowsAsync("temp_basals");
        rows.Should().HaveCount(20);
        rows.Where(row => row.DeletedAt is not null).Should().ContainSingle()
            .Which.Should().Match<StoredRow>(row => row.PumpRecordId == "712" && !row.DeletedByUser);
    }

    private static readonly string TwoMonthsPumperJson = TandemPumpLogJson.Pumper(
        PumpAssignment, "2026-11-20T10:00:00", "2026-09-20T00:00:00", "2026-11-20T10:00:00");

    private static readonly string TwoMonthsOfBasals = TandemPumpLogJson.PumpLogs(
        [Logs.Basal(500, "2026-09-25T08:00:00"), Logs.Basal(501, "2026-10-25T08:00:00"), Logs.Basal(502, "2026-11-19T08:00:00")], []);

    private static readonly DateOnly TwoMonthsFrom = new(2026, 9, 21);
    private static readonly DateOnly TwoMonthsTo = new(2026, 11, 20);

    [Fact]
    public async Task A_range_with_an_unanswered_window_deletes_nothing_in_it_and_stretches_no_basal_over_it()
    {
        await SyncAsync(TwoMonthsOfBasals, TwoMonthsPumperJson, TwoMonthsFrom, TwoMonthsTo, AfterTheBlock);
        var before = await RowsAsync("temp_basals");
        before.Should().HaveCount(3);

        await SyncAsync(
            new TandemSource(TwoMonthsPumperJson, TwoMonthsOfBasals, refuses: "startDate=2026-10-18"), TwoMonthsFrom, TwoMonthsTo, AfterTheBlock);

        (await RowsAsync("temp_basals")).Should().BeEquivalentTo(before);
    }

    [Fact]
    public async Task An_apply_is_refused_while_a_window_was_not_answered_and_the_dry_run_names_it()
    {
        await SyncAsync(TwoMonthsOfBasals, TwoMonthsPumperJson, TwoMonthsFrom, TwoMonthsTo, AfterTheBlock);
        await ExecuteAsync("UPDATE temp_basals SET start_timestamp = start_timestamp - interval '1 hour'");
        var before = await AllRowsAsync();
        Task<TandemRedateOutcome> RunAsync(bool apply) => RunRedateAsync(
            new TandemRedateOptions(null, TwoMonthsFrom, TwoMonthsTo, apply, Rezone: true), clock: AfterTheBlock,
            source: new TandemSource(TwoMonthsPumperJson, TwoMonthsOfBasals, refuses: "startDate=2026-10-19"));

        var applied = await RunAsync(apply: true);

        applied.Refused.Should().BeFalse();
        applied.Problem.Should().Contain("did not answer").And.Contain("Nothing was written.");
        (await AllRowsAsync()).Should().BeEquivalentTo(before);

        var dry = await RunAsync(apply: false);
        dry.Problem.Should().BeNull();
        dry.Report!.Unanswered.Should().ContainSingle().Which.From.Should().Be(new DateTime(2026, 10, 19));
    }

    /// <summary>
    /// The basal before one whose time cannot be read has no known end, so an apply that moves its start keeps its length.
    /// </summary>
    [Fact]
    public async Task An_apply_keeps_the_length_of_a_basal_whose_end_the_log_does_not_say()
    {
        await SyncAsync(TwoMonthsOfBasals, TwoMonthsPumperJson, TwoMonthsFrom, TwoMonthsTo, AfterTheBlock);
        var before = (await RowsAsync("temp_basals")).Single(row => row.PumpRecordId == "500");
        await ExecuteAsync("UPDATE temp_basals SET start_timestamp = start_timestamp - interval '1 hour', end_timestamp = end_timestamp - interval '1 hour'");

        var outcome = await RunRedateAsync(
            new TandemRedateOptions(null, TwoMonthsFrom, TwoMonthsTo, Apply: true, Rezone: true),
            TwoMonthsOfBasals.Replace("\"2026-10-25T08:00:00\"", "null"), TwoMonthsPumperJson, AfterTheBlock);

        outcome.Problem.Should().BeNull();
        (await RowsAsync("temp_basals")).Single(row => row.PumpRecordId == "500").Should().Match<StoredRow>(
            row => row.At == before.At && row.End == before.End);
    }

    private static TempBasal Span(string legacyId, DateTime start) => new()
    {
        LegacyId = legacyId,
        StartTimestamp = start,
        EndTimestamp = start.AddMinutes(30),
        Rate = 0.8,
        ScheduledRate = 0.8,
        Origin = TempBasalOrigin.Scheduled,
        DataSource = Source,
    };

    /// <summary>
    /// A clock resolved wrongly can put a stretch's spans among another's. The second stretch's window
    /// holds a span the first stretch carried: with the read's ids kept it soft-deletes none of them, and
    /// without them it would.
    /// </summary>
    [Fact]
    public async Task A_stretch_whose_window_overlaps_an_earlier_one_of_the_same_read_soft_deletes_none_of_its_spans()
    {
        List<TempBasal> first = [Span("overlap-a", Utc(10, 0)), Span("overlap-b", Utc(12, 0))];
        List<TempBasal> second = [Span("overlap-c", Utc(11, 0)), Span("overlap-d", Utc(13, 0))];
        var kept = first.Concat(second).Select(span => span.LegacyId!).ToHashSet();

        await using (var scope = OpenScope())
        {
            var treatments = scope.ServiceProvider.GetRequiredService<IConnectorPublisher>().Treatments;
            (await treatments.PublishTempBasalsAsync(first, Source, WriteOrigin.Backfill, CancellationToken.None, kept)).Should().BeTrue();
            (await treatments.PublishTempBasalsAsync(second, Source, WriteOrigin.Backfill, CancellationToken.None, kept)).Should().BeTrue();
        }

        (await RowsAsync("temp_basals")).Should().HaveCount(4).And.AllSatisfy(span => span.DeletedAt.Should().BeNull());

        await using (var scope = OpenScope())
        {
            var treatments = scope.ServiceProvider.GetRequiredService<IConnectorPublisher>().Treatments;
            (await treatments.PublishTempBasalsAsync(second, Source, WriteOrigin.Backfill, CancellationToken.None)).Should().BeTrue();
        }

        (await RowsAsync("temp_basals")).Where(span => span.DeletedAt is not null).Select(span => span.LegacyId)
            .Should().Equal("overlap-b");
    }

    private static readonly string AnHourLaterPumperJson =
        TandemPumpLogJson.Pumper(PumpAssignment, "2026-11-03T11:30:00", "2026-11-03T06:00:00", "2026-11-03T11:30:00");

    private static string AnHourLaterLog(params string[] more) =>
        TandemPumpLogJson.PumpLogs([.. Events, Logs.Basal(109, "2026-11-03T11:00:00"), .. more], [ClockChange]);

    private async Task<StoredRow> BasalAsync(string pumpRecordId) =>
        (await RowsAsync("temp_basals")).Single(basal => basal.PumpRecordId == pumpRecordId);

    [Fact]
    public async Task The_newest_basal_of_a_sync_ends_at_the_next_once_a_later_sync_reads_it()
    {
        await SyncAsync(SetBackLog(withClockChange: true), PumperJson, From, To);
        var running = await BasalAsync("108");
        running.End.Should().Be(Utc(15, 30));

        await SyncAsync(SetBackLog(withClockChange: true), AnHourLaterPumperJson, From, To);
        (await BasalAsync("108")).Should().Be(running, "no event has ended it yet");

        await SyncAsync(AnHourLaterLog(), AnHourLaterPumperJson, From, To);

        var ended = await BasalAsync("108");
        (ended.Id, ended.At, ended.End, ended.DeletedAt).Should().Be((running.Id, Utc(15, 0), (DateTime?)Utc(16, 0), null));
        (await BasalAsync("109")).End.Should().Be(Utc(16, 30));
        var settled = await RowsAsync("temp_basals");

        await SyncAsync(AnHourLaterLog(), AnHourLaterPumperJson, From, To);

        (await RowsAsync("temp_basals")).Should().BeEquivalentTo(settled);
    }

    [Fact]
    public async Task A_basal_whose_end_a_person_set_keeps_it_when_a_later_sync_or_re_date_reads_the_next()
    {
        await SyncAsync(SetBackLog(withClockChange: true), PumperJson, From, To);
        await ExecuteAsync(
            "UPDATE temp_basals SET end_timestamp = @end, edited_fields = 'EndTimestamp' WHERE pump_record_id = '108'", ("end", Utc(15, 10)));

        await SyncAsync(AnHourLaterLog(), AnHourLaterPumperJson, From, To);
        var outcome = await RunRedateAsync(new TandemRedateOptions(null, From, To, Apply: true), AnHourLaterLog(), AnHourLaterPumperJson);

        outcome.Problem.Should().BeNull();
        Table(outcome.Report!, "temp_basals").Ended.Should().Be(0);
        (await BasalAsync("108")).End.Should().Be(Utc(15, 10));
    }

    /// <summary>The rate and the origin follow from the start of a span, so a new end settles neither again.</summary>
    [Fact]
    public async Task An_apply_ends_the_span_the_sync_stored_running_without_a_rezone_and_changes_nothing_else_of_it()
    {
        await SyncAsync(SetBackLog(withClockChange: true), PumperJson, From, To);
        await ExecuteAsync(
            "UPDATE temp_basals SET scheduled_rate = 0.123, origin = 'Manual', additional_properties = NULL WHERE pump_record_id = '108'");
        var before = await RowsAsync("temp_basals");
        Task<TandemRedateOutcome> RunAsync(bool apply) => RunRedateAsync(
            new TandemRedateOptions(null, From, To, apply), AnHourLaterLog(), AnHourLaterPumperJson);

        var dry = await RunAsync(apply: false);

        dry.Problem.Should().BeNull();
        Table(dry.Report!, "temp_basals").Should().Match<TandemRedateTable>(t =>
            t.Ended == 1 && t.Changed == 0 && t.Clock.Count == 0 && t.Zone.Count == 0 && t.Written == 0);
        (await RowsAsync("temp_basals")).Should().BeEquivalentTo(before);

        var applied = await RunAsync(apply: true);

        Table(applied.Report!, "temp_basals").Written.Should().Be(1);
        applied.Report!.ZoneSkipped.Should().Be(0);
        (await RowsAsync("temp_basals")).Should().BeEquivalentTo(
            before.Select(b => b.PumpRecordId == "108" ? b with { End = Utc(16, 0) } : b), options => options.Excluding(b => b.UpdatedAt));
        (await CountBasalsAsync("pump_record_id = '108' AND scheduled_rate = 0.123 AND origin = 'Manual' AND additional_properties IS NULL")).Should().Be(1);

        Table((await RunAsync(apply: true)).Report!, "temp_basals").Should().Match<TandemRedateTable>(t => t.Ended == 0 && t.Written == 0);
    }

    /// <summary>Every span but the last read is ended by the pump, so the last one keeps the end the sync gave it.</summary>
    [Fact]
    public async Task An_apply_leaves_the_end_of_the_newest_span_of_its_read()
    {
        await SyncAsync(SetBackLog(withClockChange: true), PumperJson, From, To);
        var before = await RowsAsync("temp_basals");

        var outcome = await RunRedateAsync(
            new TandemRedateOptions(null, From, To, Apply: true), SetBackLog(withClockChange: true), AnHourLaterPumperJson);

        Table(outcome.Report!, "temp_basals").Ended.Should().Be(0);
        (await RowsAsync("temp_basals")).Should().BeEquivalentTo(before);
    }

    [Theory]
    [InlineData("other-connector")]
    [InlineData(null)]
    public async Task A_row_the_system_deleted_under_another_source_is_not_restored(string? source)
    {
        await SyncWithoutTheSetAsync();
        await ClearAuditLogAsync();
        var swept = await BasalAsync("102");
        await DeleteAsync("temp_basals", swept.Id, byUser: false);
        await ExecuteAsync("UPDATE temp_basals SET data_source = @other WHERE id = @id", ("other", (object?)source ?? DBNull.Value), ("id", swept.Id));

        var applied = await RedateAsync(apply: true);

        applied.Restored.Should().Be(0);
        Table(applied, "temp_basals").Should().Match<TandemRedateTable>(t =>
            t.Restorable == 0 && t.RestorableZone == 0 && t.UserDeleted == 0 && t.Unattributed == 0 && t.NotStored == 1);
        (await CountBasalsAsync("pump_record_id = '102' AND deleted_at IS NOT NULL")).Should().Be(1);
    }

    [Fact]
    public async Task A_row_that_is_live_under_another_source_is_left_and_counted_as_held_there()
    {
        await SyncWithoutTheSetAsync();
        await ClearAuditLogAsync();
        var held = await BasalAsync("102");
        await TwoTombstonesAsync(held.Id, TimeSpan.FromMinutes(2), olderByUser: false, TimeSpan.FromMinutes(1), newerByUser: false);
        await ExecuteAsync(
            "UPDATE temp_basals SET data_source = 'other-connector', deleted_at = NULL WHERE id = @id", ("id", held.Id));

        var applied = await RedateAsync(apply: true);

        (applied.Restored, applied.RestoreConflicts).Should().Be((0, 0));
        Table(applied, "temp_basals").Should().Match<TandemRedateTable>(t =>
            t.HeldElsewhere == 1 && t.Restorable == 0 && t.NotStored == 0);
        (await CountBasalsAsync("pump_record_id = '102' AND deleted_at IS NULL AND data_source = 'other-connector' AND start_timestamp = '2026-11-03T13:30:00Z'"))
            .Should().Be(1);
    }

    [Fact]
    public async Task Apply_redates_the_stored_rows_in_place_and_a_second_run_changes_nothing()
    {
        await SyncWithoutTheSetAsync();
        var before = await AllRowsAsync();

        var report = await RedateAsync(apply: true);

        Table(report, "temp_basals").Should().Match<TandemRedateTable>(t => t.Changed == 2 && t.Written == 2 && t.Skipped == 0);
        report.ClockChanges.Should().ContainSingle().Which.Shift.Should().Be(TimeSpan.FromHours(-1));

        var after = await AllRowsAsync();
        foreach (var (table, rows) in after)
        {
            rows.Select(r => r.Id).Should().BeEquivalentTo(before[table].Select(r => r.Id), "{0} is re-dated in place", table);
            rows.Should().AllSatisfy(r => r.DeletedAt.Should().BeNull());
        }

        after["temp_basals"].Select(b => (b.PumpRecordId, b.At, b.End)).Should().Equal(
            ("100", Utc(11, 0), Utc(12, 30)),
            ("102", Utc(12, 30), Utc(13, 10)),
            ("105", Utc(13, 10), Utc(14, 0)),
            ("107", Utc(14, 0), Utc(15, 0)),
            ("108", Utc(15, 0), Utc(15, 30)));
        after["sensor_glucose"].Select(g => g.At).Should().Equal(Utc(11, 1, 28), Utc(13, 11, 28));
        after["device_events"].Should().ContainSingle().Which.At.Should().Be(Utc(12, 40));
        after["pump_snapshots"].Should().ContainSingle().Which.At.Should().Be(Utc(10, 0));

        var again = await RedateAsync(apply: true);

        again.Tables.Should().AllSatisfy(t => t.Should().Match<TandemRedateTable>(x => x.Changed == 0 && x.Written == 0));
        (await AllRowsAsync()).Should().BeEquivalentTo(after);
    }

    [Fact]
    public async Task A_dry_run_reports_the_moves_and_the_rows_no_event_matched_and_writes_nothing()
    {
        await SyncWithoutTheSetAsync();
        await using (var scope = OpenScope())
            await scope.ServiceProvider.GetRequiredService<ISensorGlucoseRepository>().CreateAsync(
                new SensorGlucose { LegacyId = "tandem_cgm_7_999", DataSource = Source, Timestamp = Utc(12, 20), Mgdl = 100 },
                WriteOrigin.Backfill);
        var before = await AllRowsAsync();

        var report = await RedateAsync(apply: false);

        report.Applied.Should().BeFalse();
        Table(report, "temp_basals").Should().Match<TandemRedateTable>(t =>
            t.Stored == 5 && t.Clock.Count == 2 && t.Zone.Count == 0 && t.Unmatched == 0 && t.Written == 0);
        Table(report, "sensor_glucose").Should().Match<TandemRedateTable>(t => t.Changed == 1 && t.Unmatched == 1);
        Table(report, "device_events").Changed.Should().Be(1);
        Table(report, "pump_snapshots").Changed.Should().Be(1);
        Table(report, "temp_basals").Clock.First.Should().Be(new TandemRedateMove(Utc(12, 0), Utc(11, 0)));
        (await AllRowsAsync()).Should().BeEquivalentTo(before);
    }

    [Fact]
    public async Task A_row_the_system_deleted_is_restored_and_redated_and_one_a_person_deleted_is_left()
    {
        await SyncWithoutTheSetAsync();
        await ClearAuditLogAsync();
        var swept = (await RowsAsync("temp_basals")).Single(b => b.PumpRecordId == "102");
        var discarded = (await RowsAsync("sensor_glucose")).Single(g => g.At == Utc(12, 1, 28));
        await DeleteAsync("temp_basals", swept.Id, byUser: false);
        await DeleteAsync("sensor_glucose", discarded.Id, byUser: true);

        var dryRun = await RedateAsync(apply: false);

        Table(dryRun, "temp_basals").Should().Match<TandemRedateTable>(t => t.Restorable == 1 && t.UserDeleted == 0 && t.Unattributed == 0);
        Table(dryRun, "sensor_glucose").Should().Match<TandemRedateTable>(t => t.Restorable == 0 && t.UserDeleted == 1);
        (await RowsAsync("temp_basals")).Single(b => b.Id == swept.Id).DeletedAt.Should().NotBeNull();

        var applied = await RedateAsync(apply: true);

        applied.Restored.Should().Be(1);
        Table(applied, "temp_basals").Should().Match<TandemRedateTable>(t => t.Changed == 2 && t.Written == 2);
        var restored = (await RowsAsync("temp_basals")).Single(b => b.Id == swept.Id);
        restored.Should().Match<StoredRow>(b => b.DeletedAt == null && b.At == Utc(12, 30) && b.End == Utc(13, 10));
        var stillDeleted = (await RowsAsync("sensor_glucose")).Single(g => g.Id == discarded.Id);
        stillDeleted.Should().Match<StoredRow>(g => g.DeletedAt != null && g.DeletedByUser && g.At == Utc(12, 1, 28));
    }

    /// <summary>
    /// The re-date moves no time a person set, so the difference from the pump's clock restores no deleted row.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_system_deleted_row_is_not_restored_for_a_time_a_person_set(bool byPerson)
    {
        await SyncWithoutTheSetAsync();
        await ClearAuditLogAsync();
        var swept = (await RowsAsync("device_events"))[0];
        await DeleteAsync("device_events", swept.Id, byUser: false);
        await ExecuteAsync(
            "UPDATE device_events SET \"timestamp\" = \"timestamp\" + interval '20 minutes', edited_fields = @edited WHERE id = @id",
            ("edited", byPerson ? "Timestamp" : "Notes"), ("id", swept.Id));

        var applied = await RedateAsync(apply: true);

        applied.Restored.Should().Be(byPerson ? 0 : 1);
        ((await RowsAsync("device_events")).Single(b => b.Id == swept.Id).DeletedAt is null).Should().Be(!byPerson);
    }

    /// <summary>
    /// A tombstone without <c>deleted_by_user</c> that one audit row of a person covers. Each case holds
    /// only the row its clause reads: a per-row delete; a bulk delete recorded as the row was deleted;
    /// an allow re-import recorded after it, whose delete row retention has purged; and the bulk delete
    /// and allow re-import a person's release of a connector's rows leaves.
    /// </summary>
    [Theory]
    [InlineData("delete")]
    [InlineData("bulk_delete")]
    [InlineData("allow_reimport")]
    [InlineData("bulk_delete", "allow_reimport")]
    public async Task A_delete_a_person_audit_row_covers_is_not_restored(params string[] actions)
    {
        await SyncWithoutTheSetAsync();
        await ClearAuditLogAsync();
        var deleted = (await RowsAsync("temp_basals")).Single(b => b.PumpRecordId == "102");
        await DeleteAsync("temp_basals", deleted.Id, byUser: false);
        foreach (var action in actions)
            await ExecuteAsync(
                """
                INSERT INTO mutation_audit_log (id, tenant_id, entity_type, entity_id, action, actor_name, created_at)
                SELECT gen_random_uuid(), @tenant, 'TempBasal', CASE WHEN @action = 'delete' THEN @id END, @action, 'Person',
                       CASE WHEN @action = 'allow_reimport' THEN r.deleted_at + interval '1 hour' ELSE r.deleted_at END
                FROM temp_basals r WHERE r.id = @id
                """,
                ("tenant", Fixture.TenantId), ("id", deleted.Id), ("action", action));
        try
        {
            var dryRun = await RedateAsync(apply: false);
            var applied = await RedateAsync(apply: true);

            Table(dryRun, "temp_basals").Should().Match<TandemRedateTable>(t =>
                t.Restorable == 0 && t.UserDeleted == 1 && t.Unattributed == 0);
            applied.Restored.Should().Be(0);
            (await RowsAsync("temp_basals")).Single(b => b.Id == deleted.Id)
                .Should().Match<StoredRow>(b => b.DeletedAt != null && b.At == Utc(13, 30));
        }
        finally
        {
            await ClearAuditLogAsync();
        }
    }

    [Fact]
    public async Task A_record_a_person_deleted_after_a_system_sweep_is_not_restored()
    {
        await SyncWithoutTheSetAsync();
        await ClearAuditLogAsync();
        var swept = (await RowsAsync("temp_basals")).Single(b => b.PumpRecordId == "102");
        var personDeleted = await TwoTombstonesAsync(
            swept.Id, TimeSpan.FromHours(2), olderByUser: false, TimeSpan.FromHours(1), newerByUser: true);

        var dryRun = await RedateAsync(apply: false);
        var applied = await RedateAsync(apply: true);

        foreach (var report in new[] { dryRun, applied })
            Table(report, "temp_basals").Should().Match<TandemRedateTable>(t =>
                t.Restorable == 0 && t.UserDeleted == 1 && t.Unattributed == 0);
        applied.Restored.Should().Be(0);
        (await RowsAsync("temp_basals")).Where(b => b.LegacyId == swept.LegacyId)
            .Should().HaveCount(2).And.OnlyContain(b => b.DeletedAt != null && b.At == Utc(13, 30))
            .And.Contain(b => b.Id == personDeleted);
    }

    [Fact]
    public async Task A_record_the_system_deleted_twice_is_restored_once_from_its_newest_tombstone()
    {
        await SyncWithoutTheSetAsync();
        await ClearAuditLogAsync();
        var swept = (await RowsAsync("temp_basals")).Single(b => b.PumpRecordId == "102");
        var newest = await TwoTombstonesAsync(
            swept.Id, TimeSpan.FromHours(2), olderByUser: false, TimeSpan.FromHours(1), newerByUser: false);

        var dryRun = await RedateAsync(apply: false);
        var applied = await RedateAsync(apply: true);

        Table(dryRun, "temp_basals").Should().Match<TandemRedateTable>(t =>
            t.Restorable == 1 && t.UserDeleted == 0 && t.Unattributed == 0);
        applied.Restored.Should().Be(1);
        var rows = (await RowsAsync("temp_basals")).Where(b => b.LegacyId == swept.LegacyId).ToList();
        rows.Should().ContainSingle(b => b.DeletedAt == null)
            .Which.Should().Match<StoredRow>(b => b.Id == newest && b.At == Utc(12, 30) && b.End == Utc(13, 10));
        rows.Single(b => b.Id == swept.Id).DeletedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task A_delete_older_than_the_tenant_keeps_its_audit_rows_is_counted_and_not_restored()
    {
        await SyncWithoutTheSetAsync();
        await ClearAuditLogAsync();
        var deleted = (await RowsAsync("temp_basals")).Single(b => b.PumpRecordId == "102");
        await ExecuteAsync("UPDATE temp_basals SET deleted_at = now() - interval '3 days', deleted_by_user = false WHERE id = @id",
            ("id", deleted.Id));
        var configs = Fixture.Services.GetRequiredService<ITenantAuditConfigCache>();
        await ExecuteAsync(
            """
            INSERT INTO tenant_audit_config (id, tenant_id, read_audit_enabled, mutation_audit_retention_days)
            VALUES (gen_random_uuid(), @tenant, false, 2)
            """,
            ("tenant", Fixture.TenantId));
        configs.Invalidate(Fixture.TenantId);
        try
        {
            var dryRun = await RedateAsync(apply: false);
            var applied = await RedateAsync(apply: true);

            Table(dryRun, "temp_basals").Should().Match<TandemRedateTable>(t =>
                t.Restorable == 0 && t.UserDeleted == 0 && t.Unattributed == 1);
            applied.Restored.Should().Be(0);
            (await RowsAsync("temp_basals")).Single(b => b.Id == deleted.Id)
                .Should().Match<StoredRow>(b => b.DeletedAt != null && b.At == Utc(13, 30));
        }
        finally
        {
            await ExecuteAsync("DELETE FROM tenant_audit_config WHERE tenant_id = @tenant", ("tenant", Fixture.TenantId));
            configs.Invalidate(Fixture.TenantId);
        }

        var underTheDefault = await RedateAsync(apply: false);

        Table(underTheDefault, "temp_basals").Should().Match<TandemRedateTable>(t => t.Restorable == 1 && t.Unattributed == 0);
    }

    [Fact]
    public async Task A_row_deleted_between_the_plan_and_the_write_is_not_inserted_again()
    {
        await SyncWithoutTheSetAsync();
        var racing = (RacingTempBasals)DispatchProxy.Create<ITempBasalRepository, RacingTempBasals>();

        var outcome = await RunRedateAsync(new TandemRedateOptions(null, From, To, Apply: true),
            tempBasals: real => racing.Over(real));

        var basals = Table(outcome.Report!, "temp_basals");
        (basals.Written + basals.Skipped).Should().Be(basals.Changed);
        var rows = await RowsAsync("temp_basals");
        rows.Should().HaveCount(5);
        rows.Where(b => b.LegacyId == racing.Deleted).Should().ContainSingle().Which.DeletedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task An_apply_told_to_stop_writes_nothing_and_says_so()
    {
        await SyncWithoutTheSetAsync();
        var before = await AllRowsAsync();

        var outcome = await RunRedateAsync(new TandemRedateOptions(null, From, To, Apply: true), stop: new CancellationToken(true));

        outcome.Report!.Should().Match<TandemRedateReport>(r => r.Applied && r.Stopped);
        outcome.Report!.Tables.Should().AllSatisfy(t => t.Written.Should().Be(0));
        (await AllRowsAsync()).Should().BeEquivalentTo(before);
    }

    [Fact]
    public async Task A_pump_the_connector_does_not_follow_is_refused()
    {
        await SyncWithoutTheSetAsync();

        var outcome = await RunRedateAsync(new TandemRedateOptions("2222222", From, To, Apply: true));

        outcome.Should().Match<TandemRedateOutcome>(o => o.Refused && o.Report == null);
        outcome.Problem.Should().Contain("1111111").And.Contain("Nothing was written.");
    }

    [Fact]
    public async Task A_snapshot_stored_under_the_status_id_without_the_pump_is_redated()
    {
        await SyncWithoutTheSetAsync();
        var snapshot = (await RowsAsync("pump_snapshots")).Single();
        var withoutPump = snapshot.LegacyId!.Replace("redate-assignment_", "", StringComparison.Ordinal);
        withoutPump.Should().NotBe(snapshot.LegacyId);
        await ExecuteAsync("UPDATE pump_snapshots SET legacy_id = @legacyId WHERE id = @id",
            ("legacyId", withoutPump), ("id", snapshot.Id));

        var report = await RedateAsync(apply: true);

        Table(report, "pump_snapshots").Should().Match<TandemRedateTable>(t => t.Stored == 1 && t.Changed == 1 && t.Written == 1);
        (await RowsAsync("pump_snapshots")).Should().ContainSingle()
            .Which.Should().Match<StoredRow>(r => r.Id == snapshot.Id && r.LegacyId == withoutPump && r.At == Utc(10, 0));
    }

    [Fact]
    public async Task A_snapshot_stored_under_the_bare_status_id_stays_when_the_re_date_follows_a_pump_that_does_not_own_it()
    {
        await SyncWithoutTheSetAsync();
        var snapshot = (await RowsAsync("pump_snapshots")).Single();
        var withoutPump = snapshot.LegacyId!.Replace("redate-assignment_", "", StringComparison.Ordinal);
        await ExecuteAsync("UPDATE pump_snapshots SET legacy_id = @legacyId WHERE id = @id",
            ("legacyId", withoutPump), ("id", snapshot.Id));
        var state = new InMemoryConnectorStateStore();
        state.Vendor[BareKeyOwner.StateKey] = JsonValue.Create("another-assignment")!;
        var publisher = new Mock<IConnectorPublisher>();
        publisher.Setup(p => p.IsAvailable).Returns(true);
        publisher.Setup(p => p.State).Returns(state);

        var outcome = await RunRedateAsync(
            new TandemRedateOptions(null, From, To, true), SetBackLog(withClockChange: true), publisher: publisher.Object);

        outcome.Problem.Should().BeNull();
        Table(outcome.Report!, "pump_snapshots").Changed.Should().Be(0);
        (await RowsAsync("pump_snapshots")).Should().ContainSingle()
            .Which.Should().Match<StoredRow>(r => r.Id == snapshot.Id && r.LegacyId == withoutPump && r.At == snapshot.At);
    }

    [Fact]
    public async Task A_snapshot_stored_without_an_id_is_redated_for_the_pump_that_owns_the_bare_keys()
    {
        await SyncWithoutTheSetAsync();
        var snapshot = (await RowsAsync("pump_snapshots")).Single();
        await ExecuteAsync("UPDATE pump_snapshots SET legacy_id = NULL WHERE id = @id", ("id", snapshot.Id));

        var report = await RedateAsync(apply: true);

        Table(report, "pump_snapshots").Changed.Should().Be(1);
        (await RowsAsync("pump_snapshots")).Should().ContainSingle()
            .Which.Should().Match<StoredRow>(r => r.Id == snapshot.Id && r.LegacyId == null && r.At == Utc(10, 0));
    }

    [Fact]
    public async Task A_snapshot_stored_without_an_id_stays_when_the_re_date_follows_a_pump_that_does_not_own_the_bare_keys()
    {
        await SyncWithoutTheSetAsync();
        var snapshot = (await RowsAsync("pump_snapshots")).Single();
        await ExecuteAsync("UPDATE pump_snapshots SET legacy_id = NULL WHERE id = @id", ("id", snapshot.Id));
        var state = new InMemoryConnectorStateStore();
        state.Vendor[BareKeyOwner.StateKey] = JsonValue.Create("another-assignment")!;
        var publisher = new Mock<IConnectorPublisher>();
        publisher.Setup(p => p.IsAvailable).Returns(true);
        publisher.Setup(p => p.State).Returns(state);

        var outcome = await RunRedateAsync(
            new TandemRedateOptions(null, From, To, true), SetBackLog(withClockChange: true), publisher: publisher.Object);

        outcome.Problem.Should().BeNull();
        Table(outcome.Report!, "pump_snapshots").Changed.Should().Be(0);
        (await RowsAsync("pump_snapshots")).Should().ContainSingle()
            .Which.Should().Match<StoredRow>(r => r.Id == snapshot.Id && r.LegacyId == null && r.At == snapshot.At);
    }

    [Fact]
    public async Task A_block_stored_a_month_ahead_by_a_date_set_and_its_reverse_returns_to_its_day()
    {
        await SyncTheBlockAheadAsync();
        var before = await AllRowsAsync();
        before["pump_snapshots"].Should().HaveCount(4).And
            .AllSatisfy(s => s.At.Should().Be(new DateTime(2026, 12, 4, 12, 50, 0, DateTimeKind.Utc)));

        var report = await RedateTheBlockAsync(apply: true);

        report.PumpDates.Should().Equal((new DateOnly(2026, 11, 2), new DateOnly(2026, 12, 5)));
        report.ClockChanges.Select(c => c.Shift).Should().Equal(TimeSpan.FromDays(31), TimeSpan.FromDays(-31));
        Table(report, "pump_snapshots").Should().Match<TandemRedateTable>(t =>
            t.AheadBefore == 4 && t.AheadAfter == 0 && t.Changed == 4 && t.Written == 4);
        Table(report, "sensor_glucose").Should().Match<TandemRedateTable>(t => t.AheadBefore == 1 && t.AheadAfter == 0);
        Table(report, "temp_basals").Should().Match<TandemRedateTable>(t => t.AheadBefore == 1 && t.AheadAfter == 0);
        report.Tables.Should().AllSatisfy(t => t.Zone.Count.Should().Be(0));

        var after = await AllRowsAsync();
        after["pump_snapshots"].Should().HaveCount(4).And.AllSatisfy(s => s.At.Should().Be(Utc(12, 50)));
        after["sensor_glucose"].Should().ContainSingle().Which.At.Should().Be(Utc(12, 41, 28));
        after["temp_basals"].Select(b => (b.PumpRecordId, b.At, b.End)).Should().Equal(
            ("301", Utc(12, 0), Utc(12, 40)),
            ("303", Utc(12, 40), Utc(13, 1)),
            ("307", Utc(13, 1), Utc(14, 0)),
            ("308", Utc(14, 0), after["temp_basals"][^1].End));

        var again = await RedateTheBlockAsync(apply: true);

        again.Tables.Should().AllSatisfy(t => t.Should().Match<TandemRedateTable>(x => x.Changed == 0 && x.Written == 0));
        (await AllRowsAsync()).Should().BeEquivalentTo(after);
    }

    private async Task<TandemSnapshotDedupeReport> DedupeSnapshotsAsync(bool apply)
    {
        await using var scope = OpenScope();
        return await scope.ServiceProvider.GetRequiredService<TandemSnapshotDedupe>()
            .RunAsync(null, null, apply, CancellationToken.None, CancellationToken.None);
    }

    private async Task<Guid> FirstStoredSnapshotWithoutAnIdAsync()
    {
        await using var connection = await OpenPostgresAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT id FROM pump_snapshots WHERE tenant_id = @tenant AND data_source = @source AND legacy_id IS NULL " +
            "ORDER BY sys_created_at, id LIMIT 1";
        command.Parameters.AddWithValue("tenant", Fixture.TenantId);
        command.Parameters.AddWithValue("source", Source);
        return (Guid)(await command.ExecuteScalarAsync())!;
    }

    [Fact]
    public async Task The_snapshot_dedupe_counts_the_copies_its_apply_keeps_one_row_per_status_and_a_second_apply_deletes_nothing()
    {
        await SyncTheBlockAheadAsync();
        var stored = await RowsAsync("pump_snapshots");
        var keyed = stored.Single(s => s.LegacyId is not null);
        var earliest = await FirstStoredSnapshotWithoutAnIdAsync();

        var dryRun = await DedupeSnapshotsAsync(apply: false);

        dryRun.Should().Match<TandemSnapshotDedupeReport>(r =>
            !r.Applied && r.Read == 4 && r.Keyed == 1 && r.Statuses == 2 && r.KeptKeyed == 1 && r.KeptEarliest == 1
            && r.CopiesOfKeyed == 0 && r.CopiesOfEarliest == 2 && r.Deleted == 0);
        dryRun.Differing.Should().Equal(new TandemSnapshotTime(keyed.At, Rows: 4, Values: 2));
        (await RowsAsync("pump_snapshots")).Should().BeEquivalentTo(stored);

        var applied = await DedupeSnapshotsAsync(apply: true);

        applied.Should().Match<TandemSnapshotDedupeReport>(r => r.Applied && !r.Stopped && r.Deleted == 2);
        var after = await RowsAsync("pump_snapshots");
        after.Where(s => s.DeletedAt is null).Select(s => s.Id).Should().BeEquivalentTo([keyed.Id, earliest]);
        after.Where(s => s.DeletedAt is not null).Should().HaveCount(2).And.AllSatisfy(s => s.DeletedByUser.Should().BeFalse());

        var again = await DedupeSnapshotsAsync(apply: true);

        again.Should().Match<TandemSnapshotDedupeReport>(r => r.Read == 2 && r.Copies == 0 && r.Deleted == 0);
        (await RowsAsync("pump_snapshots")).Should().BeEquivalentTo(after);
    }

    /// <summary>The live <c>device_status_extras</c> rows of each correlation id, and the correlation id of each pump snapshot.</summary>
    private async Task<(Dictionary<Guid, int> Extras, Dictionary<Guid, Guid?> Snapshots)> CorrelationsAsync()
    {
        await using var connection = await OpenPostgresAsync();
        var extras = new Dictionary<Guid, int>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText =
                "SELECT correlation_id, count(*) FROM device_status_extras " +
                "WHERE tenant_id = @tenant AND deleted_at IS NULL GROUP BY correlation_id";
            command.Parameters.AddWithValue("tenant", Fixture.TenantId);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                extras[reader.GetGuid(0)] = (int)reader.GetInt64(1);
        }

        var snapshots = new Dictionary<Guid, Guid?>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText =
                "SELECT id, correlation_id FROM pump_snapshots WHERE tenant_id = @tenant AND data_source = @source";
            command.Parameters.AddWithValue("tenant", Fixture.TenantId);
            command.Parameters.AddWithValue("source", Source);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                snapshots[reader.GetGuid(0)] = reader.IsDBNull(1) ? null : reader.GetGuid(1);
        }

        return (extras, snapshots);
    }

    [Fact]
    public async Task The_snapshot_dedupe_deletes_copies_without_an_id_of_a_keyed_status_and_keeps_the_keyed_row_and_its_extras()
    {
        var written = new List<DeviceStatus>();
        await SyncTheBlockAheadAsync(statuses: written);
        var synced = await RowsAsync("pump_snapshots");
        var keyed = synced.Single(s => s.LegacyId is not null);
        var status = written.Single(s => s.Id == keyed.LegacyId);
        status.ExtensionData = new() { ["uploaderNote"] = JsonSerializer.SerializeToElement("kept with its status") };
        await using (var scope = OpenScope())
        {
            var statuses = scope.ServiceProvider.GetRequiredService<IDeviceStatusService>();
            await statuses.CreateDeviceStatusesAsync([status], Source, WriteOrigin.Backfill);
            var copies = Enumerable.Range(0, 2)
                .Select(_ => JsonSerializer.Deserialize<DeviceStatus>(JsonSerializer.Serialize(status))!)
                .ToList();
            copies.ForEach(copy => copy.Id = null);
            await statuses.CreateDeviceStatusesAsync(copies, Source, WriteOrigin.Backfill);
        }

        var copied = (await RowsAsync("pump_snapshots")).Where(s => synced.All(row => row.Id != s.Id)).ToList();
        copied.Should().HaveCount(2).And.AllSatisfy(s => s.Should().Match<StoredRow>(row => row.LegacyId == null && row.At == keyed.At));
        var (extrasBefore, correlations) = await CorrelationsAsync();
        var keyedCorrelation = correlations[keyed.Id]!.Value;
        var copyCorrelations = copied.Select(s => correlations[s.Id]!.Value).ToList();
        extrasBefore.Should().ContainKey(keyedCorrelation).And.ContainKeys(copyCorrelations);

        var report = await DedupeSnapshotsAsync(apply: true);

        report.Should().Match<TandemSnapshotDedupeReport>(r =>
            r.Applied && r.Read == 6 && r.Keyed == 1 && r.KeptKeyed == 1 && r.CopiesOfKeyed == 2);
        var after = await RowsAsync("pump_snapshots");
        after.Where(s => copied.Any(copy => copy.Id == s.Id)).Should().HaveCount(2)
            .And.AllSatisfy(s => s.Should().Match<StoredRow>(row => row.DeletedAt != null && !row.DeletedByUser));
        after.Single(s => s.Id == keyed.Id).Should().BeEquivalentTo(keyed, options => options.Excluding(s => s.UpdatedAt));
        var (extrasAfter, _) = await CorrelationsAsync();
        extrasAfter[keyedCorrelation].Should().Be(extrasBefore[keyedCorrelation]);
        extrasAfter.Keys.Should().NotContain(copyCorrelations);
    }

    /// <summary>Stores the month-ahead log with the stray reading moved off the zone's 15:00:28, to 10:00:28 unless <paramref name="at"/> is given.</summary>
    private async Task<StoredRow> SyncTheBlockAheadWithAStrayOffTheZoneAsync(DateTime? at = null)
    {
        await SyncTheBlockAheadAsync(stray: true);
        var stray = (await RowsAsync("sensor_glucose")).Single(g => g.At == Utc(15, 0, 28));
        await ExecuteAsync("UPDATE sensor_glucose SET \"timestamp\" = @at WHERE id = @id",
            ("at", at ?? Utc(10, 0, 28)), ("id", stray.Id));
        return stray;
    }

    private Task<TandemRedateOutcome> RedateTheBlockWithTheStrayAsync(bool apply, bool rezone = false) =>
        RunRedateAsync(new TandemRedateOptions(null, null, null, apply, rezone), AheadLog(stray: true), AheadPumperJson, BeforeTheBlock);

    [Fact]
    public async Task An_apply_writes_the_clock_moves_and_leaves_the_zone_moves_to_rezone()
    {
        await SyncTheBlockAheadWithAStrayOffTheZoneAsync();

        var dryRun = await RedateTheBlockAsync(apply: false, stray: true);
        var applied = await RedateTheBlockWithTheStrayAsync(apply: true);

        Table(dryRun, "sensor_glucose").Should().Match<TandemRedateTable>(t =>
            t.Clock.Count == 1 && t.Zone.Count == 1 && t.Zone.First == new TandemRedateMove(Utc(10, 0, 28), Utc(15, 0, 28)));
        applied.Problem.Should().BeNull();
        applied.Report!.Should().Match<TandemRedateReport>(r => r.Applied && !r.Rezone && r.ZoneSkipped == 1);
        Table(applied.Report, "sensor_glucose").Written.Should().Be(1);
        (await RowsAsync("sensor_glucose")).Select(g => g.At).Should().Equal(Utc(10, 0, 28), Utc(12, 41, 28));
        var output = new StringWriter();
        TandemRedateCommand.Write(applied.Report, ApiIntegrationTestFixture.TenantSlug, output);
        output.ToString().Split(Environment.NewLine).Should().Contain("Zone moves not written: 1; rows left deleted that --rezone restores: 0.");

        var rezoned = await RedateTheBlockWithTheStrayAsync(apply: true, rezone: true);

        rezoned.Problem.Should().BeNull();
        rezoned.Report!.Should().Match<TandemRedateReport>(r => r.Rezone && r.ZoneSkipped == 0);
        Table(rezoned.Report, "sensor_glucose").Written.Should().Be(1);
        var settled = await AllRowsAsync();
        settled["sensor_glucose"].Select(g => g.At).Should().Equal(Utc(12, 41, 28), Utc(15, 0, 28));

        var again = await RedateTheBlockWithTheStrayAsync(apply: true, rezone: true);

        again.Report!.Tables.Should().AllSatisfy(t => t.Should().Match<TandemRedateTable>(x => x.Changed == 0 && x.Written == 0));
        (await AllRowsAsync()).Should().BeEquivalentTo(settled);
    }

    [Fact]
    public async Task A_row_the_system_deleted_that_only_the_zone_moves_is_restored_only_with_rezone()
    {
        var stray = await SyncTheBlockAheadWithAStrayOffTheZoneAsync();
        await ClearAuditLogAsync();
        await DeleteAsync("sensor_glucose", stray.Id, byUser: false);

        var dryRun = await RedateTheBlockWithTheStrayAsync(apply: false);
        var applied = await RedateTheBlockWithTheStrayAsync(apply: true);

        Table(dryRun.Report!, "sensor_glucose").Should().Match<TandemRedateTable>(t =>
            t.Restorable == 0 && t.RestorableZone == 1 && t.NotStored == 0);
        dryRun.Report!.ZoneLeftDeleted.Should().Be(0, "a dry run leaves nothing deleted that an apply would not");
        applied.Report!.Should().Match<TandemRedateReport>(r => r.Restored == 0 && r.ZoneSkipped == 0 && r.ZoneLeftDeleted == 1);
        var output = new StringWriter();
        TandemRedateCommand.Write(applied.Report, ApiIntegrationTestFixture.TenantSlug, output);
        output.ToString().Split(Environment.NewLine).Should().Contain("Zone moves not written: 0; rows left deleted that --rezone restores: 1.");
        (await RowsAsync("sensor_glucose")).Single(g => g.Id == stray.Id).DeletedAt.Should().NotBeNull();

        var rezoned = await RedateTheBlockWithTheStrayAsync(apply: true, rezone: true);

        rezoned.Report!.Should().Match<TandemRedateReport>(r => r.Restored == 1 && r.ZoneLeftDeleted == 0);
        (await RowsAsync("sensor_glucose")).Single(g => g.Id == stray.Id)
            .Should().Match<StoredRow>(g => g.DeletedAt == null && g.At == Utc(15, 0, 28));
    }

    [Fact]
    public async Task Rows_left_ahead_count_the_zone_moves_only_when_rezone_writes_them()
    {
        await SyncTheBlockAheadWithAStrayOffTheZoneAsync(new DateTime(2026, 12, 20, 15, 0, 28, DateTimeKind.Utc));

        var dryRun = await RedateTheBlockWithTheStrayAsync(apply: false);
        var rezoned = await RedateTheBlockWithTheStrayAsync(apply: false, rezone: true);

        Table(dryRun.Report!, "sensor_glucose").Should().Match<TandemRedateTable>(t =>
            t.Zone.Count == 1 && t.AheadBefore == 2 && t.AheadAfter == 1);
        Table(rezoned.Report!, "sensor_glucose").Should().Match<TandemRedateTable>(t => t.AheadBefore == 2 && t.AheadAfter == 0);
    }

    /// <summary>Stores the 64-day log as a sync that read no clock change did: every time in the zone, the stretch 64 days ahead.</summary>
    private Task SyncSixtyFourDaysAheadAsync() =>
        SyncAsync(TandemPumpLogJson.PumpLogs(SixtyFourDayEvents, []), SixtyFourDaysPumperJson,
            new DateOnly(2026, 10, 27), new DateOnly(2027, 1, 6), AfterTheSixtyFourDays);

    private Task<TandemRedateOutcome> RedateTheSixtyFourDaysAsync(bool apply, DateOnly? to = null) =>
        RunRedateAsync(
            new TandemRedateOptions(null, new DateOnly(2026, 10, 27), to ?? new DateOnly(2026, 12, 4), apply),
            pumper: SixtyFourDaysPumperJson, clock: OnTheDryRunDay,
            source: new ByPumpDate(SixtyFourDaysPumperJson, [.. SixtyFourDayEvents, .. SixtyFourDaySets], SixtyFourDaySets));

    [Fact]
    public async Task A_dry_run_over_the_real_dates_reads_a_stretch_dated_64_days_ahead_under_its_pump_dates_and_moves_it_back()
    {
        await SyncSixtyFourDaysAheadAsync();
        var stored = await AllRowsAsync();
        stored["sensor_glucose"].Select(g => g.At).Should().Contain(new DateTime(2027, 1, 5, 0, 48, 28, DateTimeKind.Utc));

        var outcome = await RedateTheSixtyFourDaysAsync(apply: false);

        outcome.Problem.Should().BeNull();
        var report = outcome.Report!;
        report.PumpDates.Should().Equal(
            (new DateOnly(2026, 10, 27), new DateOnly(2026, 12, 4)), (new DateOnly(2026, 12, 30), new DateOnly(2027, 1, 5)));
        Table(report, "sensor_glucose").Should().Match<TandemRedateTable>(t =>
            t.AheadBefore == 2 && t.AheadAfter == 0 && t.Clock.Count == 2 && t.Zone.Count == 0
            && t.Clock.First == new TandemRedateMove(new DateTime(2027, 1, 1, 3, 1, 28, DateTimeKind.Utc), new DateTime(2026, 10, 29, 2, 4, 33, 73, DateTimeKind.Utc)));
        Table(report, "temp_basals").Should().Match<TandemRedateTable>(t => t.AheadBefore == 1 && t.AheadAfter == 0 && t.Zone.Count == 0);
        report.Stretches.Should().Contain(s =>
            s.First == 251230 && s.Last == 265374 && s.Events == 3 && s.Ahead == TimeSpan.FromDays(64) - new TimeSpan(0, 0, 3, 5, 73)
            && s.AheadAtLast == TimeSpan.FromDays(64) + new TimeSpan(0, 0, 56, 54, 927));
        var output = new StringWriter();
        TandemRedateCommand.Write(report, ApiIntegrationTestFixture.TenantSlug, output);
        output.ToString().Split(Environment.NewLine).Should().Contain(line =>
            line.StartsWith("  group 7 seq 251230..265374: 3 events,", StringComparison.Ordinal)
            && line.EndsWith(
                "pump clock ahead of the zone by +64d -00:03:05.0730000 at its first event, "
                + "+64d +00:56:54.9270000 at its last (the zone changed its offset within it)",
                StringComparison.Ordinal));
        report.AfterNewest.Should().BeEmpty();
        (await AllRowsAsync()).Should().BeEquivalentTo(stored);
    }

    [Fact]
    public async Task An_apply_puts_the_stretch_dated_64_days_ahead_between_its_neighbours_and_a_second_run_changes_nothing()
    {
        await SyncSixtyFourDaysAheadAsync();
        var before = await AllRowsAsync();

        var applied = await RedateTheSixtyFourDaysAsync(apply: true);

        applied.Problem.Should().BeNull();
        var after = await AllRowsAsync();
        foreach (var (table, rows) in after)
            rows.Select(r => r.Id).Should().BeEquivalentTo(before[table].Select(r => r.Id), "{0} is re-dated in place", table);
        after["sensor_glucose"].Select(g => g.At).Should().Equal(
            new DateTime(2026, 10, 29, 1, 51, 28, DateTimeKind.Utc),
            new DateTime(2026, 10, 29, 2, 4, 33, 73, DateTimeKind.Utc),
            new DateTime(2026, 11, 1, 23, 51, 33, 73, DateTimeKind.Utc),
            new DateTime(2026, 11, 2, 0, 5, 28, DateTimeKind.Utc));
        var basals = after["temp_basals"];
        basals.Select(b => b.PumpRecordId).Should().Equal("236029", "251230", "265389", "391600");
        basals.Zip(basals.Skip(1)).Should().AllSatisfy(pair => pair.First.End.Should().Be(pair.Second.At));

        var again = await RedateTheSixtyFourDaysAsync(apply: true);

        again.Report!.Tables.Should().AllSatisfy(t => t.Should().Match<TandemRedateTable>(x => x.Changed == 0 && x.Written == 0));
        (await AllRowsAsync()).Should().BeEquivalentTo(after);
    }

    [Fact]
    public async Task An_apply_whose_dates_end_before_a_later_set_is_refused_and_a_dry_run_names_the_set()
    {
        await SyncSixtyFourDaysAheadAsync();
        var before = await AllRowsAsync();
        var to = new DateOnly(2026, 10, 30);

        var dryRun = await RedateTheSixtyFourDaysAsync(apply: false, to);
        var refused = await RedateTheSixtyFourDaysAsync(apply: true, to);

        dryRun.Problem.Should().BeNull();
        dryRun.Report!.AfterNewest.Select(c => (c.SequenceNumber, c.PumpTime)).Should().Equal(
            (265385u, new DateTime(2027, 1, 4, 19, 52, 0)), (265386u, new DateTime(2026, 11, 1, 19, 52, 0)));
        refused.Should().Match<TandemRedateOutcome>(o => o.Refused && o.Report != null && !o.Report.Applied);
        refused.Problem.Should().Contain("--to").And.Contain("Nothing was written.");
        var output = new StringWriter();
        TandemRedateCommand.Write(refused.Report!, ApiIntegrationTestFixture.TenantSlug, output);
        output.ToString().Should().Contain("seq 265386, pump 2026-11-01 19:52:00, comes after the newest event read");
        (await AllRowsAsync()).Should().BeEquivalentTo(before);
    }

    /// <summary>Forwards to the real repository, and deletes the first row it is asked to update just before updating it.</summary>
    public class RacingTempBasals : DispatchProxy
    {
        private ITempBasalRepository _real = null!;

        public string? Deleted { get; private set; }

        public ITempBasalRepository Over(ITempBasalRepository real)
        {
            _real = real;
            return (ITempBasalRepository)(object)this;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(ITempBasalRepository.UpdateAsync) && Deleted is null)
                return DeleteThenUpdateAsync((Guid)args![0]!, (TempBasal)args[1]!, (CancellationToken)args[3]!);

            try
            {
                return targetMethod.Invoke(_real, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is { } inner)
            {
                ExceptionDispatchInfo.Capture(inner).Throw();
                throw;
            }
        }

        private async Task<TempBasal> DeleteThenUpdateAsync(Guid id, TempBasal row, CancellationToken ct)
        {
            Deleted = row.LegacyId;
            await _real.DeleteAsync(id, WriteOrigin.Backfill, ct);
            return await _real.UpdateAsync(id, row, WriteOrigin.Backfill, ct);
        }
    }

    /// <summary>
    /// Serves the pump-logs API as it answers: the events whose pump date lies in the dates asked for,
    /// and every clock change the pump logged, whatever the dates.
    /// </summary>
    private sealed class ByPumpDate(string pumper, IReadOnlyList<string> events, IReadOnlyList<string> clockChanges)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (!path.Contains("/api/reports/bff/pump-logs/", StringComparison.OrdinalIgnoreCase))
                return new TandemSource(pumper, string.Empty).Serve(request);

            var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
            var from = DateOnly.FromDateTime(DateTime.Parse(query["startDate"]!, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal));
            var to = DateOnly.FromDateTime(DateTime.Parse(query["endDate"]!, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal));
            var inside = events.Where(e =>
                DateOnly.FromDateTime(DateTime.Parse(JsonDocument.Parse(e).RootElement.GetProperty("pumpDateTime").GetString()!, CultureInfo.InvariantCulture))
                    is var day && day >= from && day <= to);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(TandemPumpLogJson.PumpLogs(inside, clockChanges), Encoding.UTF8, "application/json"),
            });
        }
    }

    /// <summary>Publishes through <paramref name="inner"/>, keeping each status it hands over.</summary>
    private sealed class StatusCopies(IDevicePublisher inner, List<DeviceStatus> copies) : IDevicePublisher
    {
        public Task<bool> PublishDeviceStatusAsync(
            IEnumerable<DeviceStatus> deviceStatuses, string source, WriteOrigin origin, CancellationToken cancellationToken = default)
        {
            var statuses = deviceStatuses.ToList();
            copies.AddRange(statuses);
            return inner.PublishDeviceStatusAsync(statuses, source, origin, cancellationToken);
        }

        public Task<int?> PublishRecentDeviceStatusAsync(
            IEnumerable<DeviceStatus> deviceStatuses, string source, WriteOrigin origin, CancellationToken cancellationToken = default) =>
            inner.PublishRecentDeviceStatusAsync(deviceStatuses, source, origin, cancellationToken);

        public Task<bool> PublishDeviceEventsAsync(
            IEnumerable<DeviceEvent> records, string source, WriteOrigin origin, CancellationToken cancellationToken = default) =>
            inner.PublishDeviceEventsAsync(records, source, origin, cancellationToken);

        public Task<bool> RecordAidConfigurationAsync(Settings document, string source, CancellationToken cancellationToken = default) =>
            inner.RecordAidConfigurationAsync(document, source, cancellationToken);

        public Task<bool> RedateDeviceEventsAsync(
            IEnumerable<DeviceEvent> records, string source, CancellationToken cancellationToken = default) =>
            inner.RedateDeviceEventsAsync(records, source, cancellationToken);

        public Task<bool> RedatePumpSnapshotsAsync(
            IEnumerable<PumpSnapshot> records, string source, CancellationToken cancellationToken = default) =>
            inner.RedatePumpSnapshotsAsync(records, source, cancellationToken);

        public Task<bool> PublishPatientDevicesAsync(
            IEnumerable<PatientDevice> devices, string source, WriteOrigin origin, CancellationToken cancellationToken = default) =>
            inner.PublishPatientDevicesAsync(devices, source, origin, cancellationToken);

        public Task<MirroredRows?> MirrorPatientDevicesAsync(
            IReadOnlyList<PatientDevice> devices, IReadOnlyCollection<Guid> copiedBefore, string source, CancellationToken cancellationToken = default) =>
            inner.MirrorPatientDevicesAsync(devices, copiedBefore, source, cancellationToken);

        public Task<bool> HasPatientDevicesAsync(CancellationToken cancellationToken = default) =>
            inner.HasPatientDevicesAsync(cancellationToken);

        public Task<IReadOnlyDictionary<string, DateTime>> GetStoredDeviceStatusIdsAsync(
            string source, DateTime from, DateTime to, CancellationToken cancellationToken = default) =>
            inner.GetStoredDeviceStatusIdsAsync(source, from, to, cancellationToken);

        public Task<int> DeleteDeviceStatusesAsync(
            string source, IReadOnlySet<string> ids, CancellationToken cancellationToken = default) =>
            inner.DeleteDeviceStatusesAsync(source, ids, cancellationToken);

        public Task<DateTime?> GetLatestDeviceStatusTimestampAsync(
            string source, DateTime notAfter, CancellationToken cancellationToken = default) =>
            inner.GetLatestDeviceStatusTimestampAsync(source, notAfter, cancellationToken);
    }

    private sealed class TandemSource(string pumper, string pumpLogs, string? refuses = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Serve(request);

        public Task<HttpResponseMessage> Serve(HttpRequestMessage request)
        {
            if (refuses is not null && request.RequestUri?.Query.Contains(refuses, StringComparison.Ordinal) == true)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));

            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            var body = path.Contains("/api/reports/bff/pumper/", StringComparison.OrdinalIgnoreCase) ? pumper
                : path.Contains("/api/reports/bff/pump-logs/", StringComparison.OrdinalIgnoreCase) ? pumpLogs
                : null;
            return Task.FromResult(body is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private sealed class SignedInTokens() : TandemAuthTokenProvider(
        new HttpClient(),
        new ConnectorTokenCache(TimeProvider.System),
        new ConnectorServerResolver<TandemConnectorConfiguration>(null, null, null),
        ResolvedTenant.Accessor(),
        NullLogger<TandemAuthTokenProvider>.Instance,
        Mock.Of<IRetryDelayStrategy>(), timeProvider: TimeProvider.System)
    {
        protected override Task<(string? Token, DateTime ExpiresAt, IReadOnlyDictionary<string, string>? Metadata)>
            AcquireTokenAsync(TandemConnectorConfiguration config, CancellationToken cancellationToken) =>
            Task.FromResult<(string?, DateTime, IReadOnlyDictionary<string, string>?)>((
                "fake-token",
                DateTime.UtcNow.AddHours(1),
                new Dictionary<string, string> { [PumperIdKey] = "pumper-1", [AccountIdKey] = "account-1" }));
    }
}
