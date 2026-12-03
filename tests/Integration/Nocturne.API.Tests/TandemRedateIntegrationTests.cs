using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Connectors.Tandem;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Tandem.Configurations;
using Nocturne.Connectors.Tandem.Services;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Connectors;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A pump in New York whose clock was not moved when daylight saving ended, set back an hour on
/// 2026-11-03. A sync that did not read the set stored the hour before it an hour late, so the
/// basal span before the set ran past the one after it. The re-date reads the log again with the
/// set and moves the stored rows in place.
/// </summary>
[Collection(ApiIntegrationShards.Eight)]
[Trait("Category", "Integration")]
public class TandemRedateIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private static readonly DateTime TandemEpoch = new(2008, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private const string PumperJson = """
        {"pumps": [{"assignmentId": "redate-assignment", "serialNumber": "1111111", "modelNumber": "0", "modelName": "Tandem Mobi", "softwareVersion": "1.0", "maxDateOfEvents": "2026-11-03T10:30:00", "availableDataRange": {"start": "2026-11-03T06:00:00", "end": "2026-11-03T10:30:00"}}]}
        """;

    private static readonly string ClockChange = Event(13, 104, "2026-11-03T09:00:00",
        """{"timePrior": 32400000, "timeAfter": 28800000, "rawRtcTime": 0}""");

    private static readonly string[] Events =
    [
        Event(81, 99, "2026-11-03T06:00:00",
            """{"dailyTotalBasal": 10.5, "lastBasalRate": 0.8, "iob": 1.5, "batteryChargePercentMSBRaw": 15, "batteryChargePercentLSBRaw": 0, "batteryLipoMilliVolts": 4000}"""),
        Basal(100, "2026-11-03T07:00:00"),
        Cgm(101, "2026-11-03T07:01:31", "2026-11-03T07:01:28", 140),
        Basal(102, "2026-11-03T08:30:00"),
        Event(33, 103, "2026-11-03T08:40:00", """{"insulinVolume": 180, "v2Volume": 0}"""),
        Basal(105, "2026-11-03T08:10:00"),
        Cgm(106, "2026-11-03T08:11:31", "2026-11-03T08:11:28", 150),
        Basal(107, "2026-11-03T09:00:00"),
        Basal(108, "2026-11-03T10:00:00"),
    ];

    private static readonly DateOnly From = new(2026, 11, 2);
    private static readonly DateOnly To = new(2026, 11, 4);

    private readonly TandemConnectorConfiguration _config = new()
    {
        Email = "email@example.com",
        Password = "password",
        Region = "US",
        PumpSerialNumber = "11111111",
        TimeZoneId = "America/New_York",
    };

    private static string Event(int code, uint seq, string wall, string properties) =>
        $$"""{"eventCode": {{code}}, "sequenceGroup": 7, "sequenceNumber": {{seq}}, "pumpDateTime": "{{wall}}", "eventProperties": {{properties}}}""";

    private static string Basal(uint seq, string wall) =>
        Event(279, seq, wall, """{"commandedRateSource": 3, "commandedRate": 800, "profileBasalRate": 800, "algorithmRate": 800, "tempRate": 65535}""");

    private static string Cgm(uint seq, string wall, string egvWall, int mgdl)
    {
        var egv = (long)(DateTime.SpecifyKind(DateTime.Parse(egvWall), DateTimeKind.Utc) - TandemEpoch).TotalSeconds;
        return Event(399, seq, wall,
            $$"""{"glucoseValueStatus": 0, "cgmDataType": [0], "rate": 0, "algorithmState": 32, "rssi": -78, "currentGlucoseDisplayValue": {{mgdl}}, "egvTimeStamp": {{egv}}, "egvInfoBitmask": [0], "interval": 0}""");
    }

    private static string PumpLogs(bool withClockChange) =>
        $$"""{"events": [{{string.Join(",", Events)}}], "clockChanges": [{{(withClockChange ? ClockChange : "")}}]}""";

    private static DateTime Utc(int hour, int minute, int second = 0) =>
        new(2026, 11, 3, hour, minute, second, DateTimeKind.Utc);

    private AsyncServiceScope OpenScope() => TenantJobScope.Open(
        Fixture.Services,
        new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false),
        "test:tandem-redate");

    private static TandemConnectorService Connector(bool withClockChange, IConnectorPublisher? publisher = null) =>
        new(
            new HttpClient(new TandemSource(PumpLogs(withClockChange))),
            new ConnectorServerResolver<TandemConnectorConfiguration>(null, null, null),
            NullLogger<TandemConnectorService>.Instance,
            Mock.Of<IRetryDelayStrategy>(),
            new SignedInTokens(),
            publisher);

    /// <summary>Stores the log as a sync that did not read the set did: every time in the zone.</summary>
    private async Task SyncWithoutTheSetAsync()
    {
        await using var scope = OpenScope();
        var store = scope.ServiceProvider.GetRequiredService<IConnectorPublisher>();
        var publisher = new Mock<IConnectorPublisher>();
        publisher.Setup(p => p.IsAvailable).Returns(true);
        publisher.Setup(p => p.Glucose).Returns(store.Glucose);
        publisher.Setup(p => p.Treatments).Returns(store.Treatments);
        publisher.Setup(p => p.Device).Returns(store.Device);
        publisher.Setup(p => p.Metadata).Returns(store.Metadata);
        publisher.Setup(p => p.State).Returns(new InMemoryConnectorStateStore());

        var result = await Connector(withClockChange: false, publisher.Object).SyncDataAsync(
            new SyncRequest { From = From.ToDateTime(TimeOnly.MinValue), To = To.ToDateTime(TimeOnly.MinValue) },
            _config, CancellationToken.None);
        result.Success.Should().BeTrue();
    }

    private async Task<TandemRedateReport> RedateAsync(bool apply)
    {
        await using var scope = OpenScope();
        var services = scope.ServiceProvider;
        var configurations = new Mock<IConnectorConfigurationLoader<TandemConnectorConfiguration>>();
        configurations.Setup(c => c.LoadForTenantAsync(It.IsAny<CancellationToken>())).ReturnsAsync(_config);

        var redate = new TandemRedate(
            Connector(withClockChange: true),
            configurations.Object,
            services.GetRequiredService<ISensorGlucoseRepository>(),
            services.GetRequiredService<IBolusRepository>(),
            services.GetRequiredService<ICarbIntakeRepository>(),
            services.GetRequiredService<IBolusCalculationRepository>(),
            services.GetRequiredService<ITempBasalRepository>(),
            services.GetRequiredService<IDeviceEventRepository>(),
            services.GetRequiredService<IPumpSnapshotRepository>(),
            services.GetRequiredService<ISystemEventRepository>(),
            services.GetRequiredService<IStateSpanRepository>(),
            services.GetRequiredService<IBasalRateResolver>(),
            TimeProvider.System);

        var outcome = await redate.RunAsync(new TandemRedateOptions(null, From, To, apply), CancellationToken.None);
        outcome.Problem.Should().BeNull();
        var writer = new StringWriter();
        TandemRedateCommand.Write(outcome.Report!, ApiIntegrationTestFixture.TenantSlug, writer);
        Output.WriteLine(writer.ToString());
        return outcome.Report!;
    }

    private sealed record StoredRow(
        Guid Id, string LegacyId, string? PumpRecordId, DateTime At, DateTime? End, DateTime? DeletedAt, bool DeletedByUser,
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
            $"WHERE tenant_id = @tenant AND legacy_id LIKE 'tandem%' ORDER BY {at}, legacy_id";
        command.Parameters.AddWithValue("tenant", Fixture.TenantId);

        var rows = new List<StoredRow>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            rows.Add(new StoredRow(
                reader.GetGuid(0),
                reader.GetString(1),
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

    private async Task DeleteAsync(string table, Guid id, bool byUser)
    {
        await using var connection = await OpenPostgresAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"UPDATE {table} SET deleted_at = now(), deleted_by_user = @byUser WHERE id = @id";
        command.Parameters.AddWithValue("byUser", byUser);
        command.Parameters.AddWithValue("id", id);
        (await command.ExecuteNonQueryAsync()).Should().Be(1);
    }

    private static TandemRedateTable Table(TandemRedateReport report, string table) =>
        report.Tables.Single(t => t.Table == table);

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

    [Fact]
    public async Task Apply_redates_the_stored_rows_in_place_and_a_second_run_changes_nothing()
    {
        await SyncWithoutTheSetAsync();
        var before = await AllRowsAsync();

        var report = await RedateAsync(apply: true);

        Table(report, "temp_basals").Should().Match<TandemRedateTable>(t => t.Changed == 2 && t.Written == 2);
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
    public async Task A_dry_run_reports_the_moves_and_writes_nothing()
    {
        await SyncWithoutTheSetAsync();
        var before = await AllRowsAsync();

        var report = await RedateAsync(apply: false);

        report.Applied.Should().BeFalse();
        Table(report, "temp_basals").Should().Match<TandemRedateTable>(t => t.Stored == 5 && t.Changed == 2 && t.Written == 0);
        Table(report, "sensor_glucose").Changed.Should().Be(1);
        Table(report, "device_events").Changed.Should().Be(1);
        Table(report, "pump_snapshots").Changed.Should().Be(1);
        Table(report, "temp_basals").First.Should().Be(new TandemRedateMove(Utc(12, 0), Utc(11, 0)));
        (await AllRowsAsync()).Should().BeEquivalentTo(before);
    }

    [Fact]
    public async Task A_row_the_system_deleted_is_restored_and_redated_and_one_a_person_deleted_is_left()
    {
        await SyncWithoutTheSetAsync();
        var swept = (await RowsAsync("temp_basals")).Single(b => b.PumpRecordId == "102");
        var discarded = (await RowsAsync("sensor_glucose")).Single(g => g.At == Utc(12, 1, 28));
        await DeleteAsync("temp_basals", swept.Id, byUser: false);
        await DeleteAsync("sensor_glucose", discarded.Id, byUser: true);

        var dryRun = await RedateAsync(apply: false);

        Table(dryRun, "temp_basals").Should().Match<TandemRedateTable>(t => t.Restorable == 1 && t.UserDeleted == 0);
        Table(dryRun, "sensor_glucose").Should().Match<TandemRedateTable>(t => t.Restorable == 0 && t.UserDeleted == 1);
        (await RowsAsync("temp_basals")).Single(b => b.Id == swept.Id).DeletedAt.Should().NotBeNull();

        var applied = await RedateAsync(apply: true);

        applied.Restored.Should().Be(1);
        var restored = (await RowsAsync("temp_basals")).Single(b => b.Id == swept.Id);
        restored.Should().Match<StoredRow>(b => b.DeletedAt == null && b.At == Utc(12, 30) && b.End == Utc(13, 10));
        var stillDeleted = (await RowsAsync("sensor_glucose")).Single(g => g.Id == discarded.Id);
        stillDeleted.Should().Match<StoredRow>(g => g.DeletedAt != null && g.DeletedByUser && g.At == Utc(12, 1, 28));
    }

    [Fact]
    public async Task A_snapshot_stored_under_the_status_id_without_the_pump_is_redated()
    {
        await SyncWithoutTheSetAsync();
        var snapshot = (await RowsAsync("pump_snapshots")).Single();
        var withoutPump = snapshot.LegacyId.Replace("redate-assignment_", "", StringComparison.Ordinal);
        withoutPump.Should().NotBe(snapshot.LegacyId);
        await using (var connection = await OpenPostgresAsync())
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE pump_snapshots SET legacy_id = @legacyId WHERE id = @id";
            command.Parameters.AddWithValue("legacyId", withoutPump);
            command.Parameters.AddWithValue("id", snapshot.Id);
            (await command.ExecuteNonQueryAsync()).Should().Be(1);
        }

        var report = await RedateAsync(apply: true);

        Table(report, "pump_snapshots").Should().Match<TandemRedateTable>(t => t.Stored == 1 && t.Changed == 1 && t.Written == 1);
        (await RowsAsync("pump_snapshots")).Should().ContainSingle()
            .Which.Should().Match<StoredRow>(r => r.Id == snapshot.Id && r.LegacyId == withoutPump && r.At == Utc(10, 0));
    }

    private sealed class TandemSource(string pumpLogs) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            var body = path.Contains("/api/reports/bff/pumper/", StringComparison.OrdinalIgnoreCase) ? PumperJson
                : path.Contains("/api/reports/bff/pump-logs/", StringComparison.OrdinalIgnoreCase) ? pumpLogs
                : null;
            return Task.FromResult(body is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private sealed class SignedInTokens() : TandemAuthTokenProvider(
        new HttpClient(),
        new ConnectorTokenCache(),
        new ConnectorServerResolver<TandemConnectorConfiguration>(null, null, null),
        ResolvedTenant.Accessor(),
        NullLogger<TandemAuthTokenProvider>.Instance,
        Mock.Of<IRetryDelayStrategy>())
    {
        protected override Task<(string? Token, DateTime ExpiresAt, IReadOnlyDictionary<string, string>? Metadata)>
            AcquireTokenAsync(TandemConnectorConfiguration config, CancellationToken cancellationToken) =>
            Task.FromResult<(string?, DateTime, IReadOnlyDictionary<string, string>?)>((
                "fake-token",
                DateTime.UtcNow.AddHours(1),
                new Dictionary<string, string> { [PumperIdKey] = "pumper-1", [AccountIdKey] = "account-1" }));
    }
}
