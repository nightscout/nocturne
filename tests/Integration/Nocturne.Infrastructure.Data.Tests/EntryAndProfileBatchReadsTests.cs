using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Tests.Rls;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests;

/// <summary>
/// The reads and writes an entry or profile batch makes, against PostgreSQL as <c>nocturne_app</c>:
/// how many statements each is whatever it is asked for.
/// </summary>
[Trait("Category", "Integration")]
[Collection("RLS completeness")]
public class EntryAndProfileBatchReadsTests(RlsCompletenessFixture fx)
{
    private static readonly DateTime Start = new(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task GetCorrelationIdsByLegacyIdAsync_ReadsEveryIdInOneStatement()
    {
        await using var store = await OpenAsync();
        var readings = Readings(store);
        await readings.BulkCreateAsync(
            [.. Enumerable.Range(0, 120).Select(i => Reading($"sg-{i}", i, correlationId: Guid.CreateVersion7()))],
            WriteOrigin.Live);
        store.Recorder.Clear();

        var found = await readings.GetCorrelationIdsByLegacyIdAsync([.. Enumerable.Range(0, 100).Select(i => $"sg-{i}"), "absent"]);

        store.Recorder.Count("SELECT").Should().Be(1);
        found.Should().HaveCount(100);
    }

    /// <summary>
    /// The read an entry batch makes for its served-shaped ids, an upload's write-back echoes or an
    /// edit's id: one statement per fifty ids, finding the reading a uuid prefix names.
    /// </summary>
    [Fact]
    public async Task GetByServedIdsAsync_OfReadings_ReadsFiftyIdsPerStatement()
    {
        await using var store = await OpenAsync();
        var readings = Readings(store);
        var unkeyed = (await readings.BulkCreateAsync([Reading(null, 0)], WriteOrigin.Live)).Single();
        store.Recorder.Clear();

        string[] ids =
        [
            MongoObjectId.FromGuid(unkeyed.Id),
            .. Enumerable.Range(1, 99).Select(i => $"5e00{i:x4}0000700080000000"),
        ];
        var found = await readings.GetByServedIdsAsync(ids);

        store.Recorder.Count("SELECT").Should().Be(2, "fifty served ids are read per statement");
        found.Select(r => r.Id).Should().Equal(unkeyed.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BulkUpsertAsync_OfReadings_RunsTheSameStatementsForOneAndFifty(bool resend)
    {
        var one = await UpsertStatementsAsync(1, resend);
        var fifty = await UpsertStatementsAsync(50, resend);

        fifty.Should().Equal(one);
    }

    private async Task<List<string>> UpsertStatementsAsync(int size, bool resend)
    {
        await using var store = await OpenAsync();
        var readings = Readings(store);
        List<SensorGlucose> Batch(double mgdl) => [.. Enumerable.Range(0, size).Select(i => Reading($"sg-{i}", i, mgdl))];
        if (resend)
            await readings.BulkUpsertAsync(Batch(100), WriteOrigin.Live);
        store.Recorder.Clear();

        await readings.BulkUpsertAsync(Batch(150), WriteOrigin.Live);

        return [.. store.Recorder.All.Select(s => s.Split(' ', 2)[0])];
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BulkUpsertByLegacyIdAsync_OfSettings_RunsTheSameStatementsForOneAndFifty(bool resend)
    {
        var one = await SettingsStatementsAsync(1, resend);
        var fifty = await SettingsStatementsAsync(50, resend);

        fifty.Should().Equal(one);
    }

    private async Task<List<string>> SettingsStatementsAsync(int size, bool resend)
    {
        await using var store = await OpenAsync();
        var settings = new TherapySettingsRepository(store.Factory, new SystemAuditContext(), NullLogger<TherapySettingsRepository>.Instance);
        List<TherapySettings> Batch(double dia) =>
            [.. Enumerable.Range(0, size).Select(i => new TherapySettings
            {
                LegacyId = $"doc-{i}:Default", ProfileName = "Default", Timestamp = Start.AddHours(i), Dia = dia,
            })];
        if (resend)
            await settings.BulkUpsertByLegacyIdAsync(Batch(3), WriteOrigin.Live);
        store.Recorder.Clear();

        await settings.BulkUpsertByLegacyIdAsync(Batch(4), WriteOrigin.Live, preserveStoredCorrelationId: true);

        return [.. store.Recorder.All.Select(s => s.Split(' ', 2)[0])];
    }

    [Fact]
    public async Task ScheduleSiblingReads_ReadEveryRowInOneStatementEach()
    {
        await using var store = await OpenAsync();
        var basal = new BasalScheduleRepository(store.Factory, new SystemAuditContext(), NullLogger<BasalScheduleRepository>.Instance);
        var groups = Enumerable.Range(0, 30).Select(_ => Guid.CreateVersion7()).ToList();
        await basal.BulkCreateAsync(
            [.. groups.Select((g, i) => new BasalSchedule { LegacyId = $"doc-{i}:Default", ProfileName = "Default", Timestamp = Start.AddHours(i), CorrelationId = g })],
            WriteOrigin.Live);
        store.Recorder.Clear();

        var byCorrelation = await basal.GetByCorrelationIdsAsync(groups);
        var byLegacyId = await basal.GetByLegacyIdsAsync([.. Enumerable.Range(0, 30).Select(i => $"doc-{i}:Default")]);

        store.Recorder.Count("SELECT").Should().Be(2);
        byCorrelation.Should().HaveCount(30);
        byLegacyId.Should().HaveCount(30);
    }

    [Fact]
    public async Task GetNamedRowsAsync_ReadsEveryIdInOneStatement_ForTheTenantOnly()
    {
        await using var store = await OpenAsync();
        await using var other = await OpenAsync();
        var settings = Settings(store);
        await settings.BulkCreateAsync(
            [
                .. Enumerable.Range(0, 30).Select(i => Setting($"doc-{i}:Default", "Default", i)),
                Setting("doc-0:Night", "Night", 1),
            ],
            WriteOrigin.Live);
        await Settings(other).BulkCreateAsync([Setting("doc-0:Default", "Foreign", 0)], WriteOrigin.Live);
        store.Recorder.Clear();

        var named = await settings.GetNamedRowsAsync([.. Enumerable.Range(0, 30).Select(i => $"doc-{i}"), "doc-1:Default", "absent"]);

        store.Recorder.Count("SELECT").Should().Be(1);
        named["doc-0"].Select(r => r.ProfileName).Should().BeEquivalentTo("Default", "Night");
        named["doc-1:Default"].Should().ContainSingle().Which.LegacyId.Should().Be("doc-1:Default");
        named.Should().NotContainKey("absent");
        named.Should().HaveCount(31);
        named.Values.SelectMany(rows => rows).Select(r => r.ProfileName).Should().NotContain("Foreign");
    }

    [Fact]
    public async Task GetByGuidRangesAsync_ReadsEveryRangeInOneStatement_ForTheTenantOnly()
    {
        await using var store = await OpenAsync();
        await using var other = await OpenAsync();
        var settings = Settings(store);
        var mine = await settings.BulkCreateAsync([Setting(null, "Default", 0), Setting(null, "Night", 1)], WriteOrigin.Live);
        var foreign = (await Settings(other).BulkCreateAsync([Setting(null, "Foreign", 0)], WriteOrigin.Live)).Single();
        store.Recorder.Clear();

        var found = await settings.GetByGuidRangesAsync(
        [
            .. mine.Select(row => (row.Id.ToString(), row.Id, row.Id)),
            ("foreign", foreign.Id, foreign.Id),
            ("absent", Guid.CreateVersion7(), Guid.CreateVersion7()),
        ]);

        store.Recorder.Count("SELECT").Should().Be(1);
        found.Keys.Should().BeEquivalentTo(mine.Select(row => row.Id.ToString()));
        found[mine[1].Id.ToString()].ProfileName.Should().Be("Night");
    }

    [Fact]
    public async Task GetByGuidRangesAsync_OfARangeHoldingSeveralRows_FindsTheLowestLiveId()
    {
        await using var store = await OpenAsync();
        var settings = Settings(store);
        var ids = Enumerable.Range(0, 4).Select(_ => Guid.CreateVersion7()).Order().ToList();
        var rows = (await settings.BulkCreateAsync(
            [Setting(null, "A", 0, ids[0]), Setting(null, "B", 1, ids[1]), Setting(null, "C", 2, ids[2]), Setting(null, "D", 3, ids[3])], WriteOrigin.Live))
            .OrderBy(row => row.Id)
            .ToList();
        rows.Select(row => row.Id).Should().Equal(ids);
        // The update writes the lowest row's live version after the others, so the heap does not hold it first.
        var lowest = rows[0];
        lowest.Dia = 4;
        await settings.UpdateAsync(lowest.Id, lowest, WriteOrigin.Live);
        var ranges = new[] { ("wide", rows[0].Id, rows[2].Id), ("alone", rows[3].Id, rows[3].Id) };

        var found = await settings.GetByGuidRangesAsync(ranges);

        found["wide"].Id.Should().Be(rows[0].Id);
        found["alone"].Id.Should().Be(rows[3].Id);

        await settings.DeleteAsync(rows[0].Id, WriteOrigin.Live);

        (await settings.GetByGuidRangesAsync(ranges))["wide"].Id.Should().Be(rows[1].Id);
    }

    [Fact]
    public async Task GetByGuidRangesAsync_OfMoreRangesThanOneStatementTakes_ReadsEveryChunk()
    {
        await using var store = await OpenAsync();
        var settings = Settings(store);
        var rows = await settings.BulkCreateAsync([Setting(null, "First", 0), Setting(null, "Last", 1)], WriteOrigin.Live);
        var ranges = new List<(string, Guid, Guid)>();
        ranges.Add(("first", rows[0].Id, rows[0].Id));
        ranges.AddRange(Enumerable.Range(0, LegacyWireIdLookups.OwnIdRangesPerQuery).Select(i =>
        {
            var absent = Guid.CreateVersion7();
            return ($"absent-{i}", absent, absent);
        }));
        ranges.Add(("last", rows[1].Id, rows[1].Id));
        store.Recorder.Clear();

        var found = await settings.GetByGuidRangesAsync(ranges);

        store.Recorder.Count("SELECT").Should().Be(2);
        found.Keys.Should().BeEquivalentTo("first", "last");
    }

    [Fact]
    public async Task GetNamedRowsAsync_OfMoreIdsThanOneStatementTakes_ReadsEveryChunk()
    {
        await using var store = await OpenAsync();
        var settings = Settings(store);
        await settings.BulkCreateAsync([Setting("doc-first:Default", "Default", 0), Setting("doc-last:Default", "Default", 1)], WriteOrigin.Live);
        string[] ids =
        [
            "doc-first",
            .. Enumerable.Range(0, LegacyWireIdLookups.OwnIdRangesPerQuery).Select(i => $"absent-{i}"),
            "doc-last",
        ];
        store.Recorder.Clear();

        var named = await settings.GetNamedRowsAsync(ids);

        store.Recorder.Count("SELECT").Should().Be(2);
        named.Keys.Should().BeEquivalentTo("doc-first", "doc-last");
    }

    private static TherapySettingsRepository Settings(Store store) =>
        new(store.Factory, new SystemAuditContext(), NullLogger<TherapySettingsRepository>.Instance);

    private static TherapySettings Setting(string? legacyId, string profileName, int hour, Guid id = default) => new()
    {
        Id = id,
        LegacyId = legacyId,
        ProfileName = profileName,
        Timestamp = Start.AddHours(hour),
        Dia = 3,
    };

    private static SensorGlucoseRepository Readings(Store store) =>
        new(store.Factory, Mock.Of<IDuplicateLinker>(), new SystemAuditContext(), NullLogger<SensorGlucoseRepository>.Instance, TimeProvider.System);

    private static SensorGlucose Reading(string? legacyId, int minute, double mgdl = 100, Guid? correlationId = null) => new()
    {
        LegacyId = legacyId, Timestamp = Start.AddMinutes(5 * minute), Mgdl = mgdl, Device = "xDrip", CorrelationId = correlationId,
    };

    private async Task<Store> OpenAsync()
    {
        var tenant = Guid.NewGuid();
        await using (var migrator = await fx.OpenMigratorConnectionAsync())
            await migrator.SeedTenantAsync(tenant, $"epbr-{tenant:N}", "entry-profile-batch-reads");

        var conn = await fx.OpenAppConnectionAsync();
        await conn.PinTenantAsync(tenant);

        var recorder = new StatementRecorder();
        var context = TestContexts.ContextOver(conn, tenant, recorder);
        return new Store(conn, context, recorder);
    }

    private sealed class Store(NpgsqlConnection connection, NocturneDbContext context, StatementRecorder recorder) : IAsyncDisposable
    {
        public NocturneDbContext Context { get; } = context;
        public StatementRecorder Recorder { get; } = recorder;
        public INocturneDbContextFactory Factory { get; } = new TestNocturneDbContextFactory(context);

        public async ValueTask DisposeAsync()
        {
            await Context.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
