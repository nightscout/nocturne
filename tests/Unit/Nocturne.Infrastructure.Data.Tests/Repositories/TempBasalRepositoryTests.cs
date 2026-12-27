using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
public class TempBasalRepositoryTests : IDisposable
{
    private static readonly Guid TenantA = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid TenantB = Guid.Parse("00000000-0000-0000-0000-000000000002");

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly TempBasalRepository _repository;
    private readonly TestAuditActor _actor = new();

    public TempBasalRepositoryTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantA, "tenant-a")
            .SeedTenant(TenantB, "tenant-b");

        _context = _db.CreateContext();
        _repository = new TempBasalRepository(
            new TestNocturneDbContextFactory(_context),
            new Mock<IDuplicateLinker>().Object,
            _actor,
            NullLogger<TempBasalRepository>.Instance);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private async Task<List<Guid>> SeedAsync(Guid tenantId, params (DateTime start, DateTime? end, double rate)[] rows)
    {
        var ids = new List<Guid>();
        foreach (var (start, end, rate) in rows)
        {
            var id = Guid.CreateVersion7();
            ids.Add(id);
            _context.TempBasals.Add(new TempBasalEntity
            {
                Id = id,
                TenantId = tenantId,
                Timestamp = start,
                EndTimestamp = end,
                UtcOffset = 0,
                Rate = rate,
                Origin = "test",
                SysCreatedAt = DateTime.UtcNow,
                SysUpdatedAt = DateTime.UtcNow,
            });
        }
        await _context.SaveChangesAsync();
        return ids;
    }

    /// <summary>A suspend stored with a percent, as rows were before writes dropped it, resolves no rate.</summary>
    [Theory]
    [InlineData("Suspended", false)]
    [InlineData("Manual", true)]
    public async Task ScheduleDerived_LeavesOutASuspend(string origin, bool derived)
    {
        var id = (await SeedAsync(TenantA, (DateTime.UtcNow.AddHours(-1), DateTime.UtcNow, 0.5))).Single();
        var row = await _context.TempBasals.SingleAsync(t => t.Id == id);
        (row.Origin, row.Percent, row.RateFromSchedule) = (origin, -50, true);
        await _context.SaveChangesAsync();

        (await _repository.HasScheduleDerivedAsync()).Should().Be(derived);
        (await _repository.GetScheduleDerivedAsync(null, null, null, 10)).Should().HaveCount(derived ? 1 : 0);
    }

    /// <summary>
    /// Four percent temps, three of them at one instant and so on two pages, and a fifth at the start of the next schedule,
    /// read two at a time.
    /// </summary>
    [Fact]
    public async Task ScheduleDerived_HoldsEachTempFromTheScheduleStartUpToTheNext_Once()
    {
        var from = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
        var to = from.AddHours(6);
        var ids = await SeedAsync(
            TenantA, (from, null, 0.5), (from.AddHours(1), null, 0.5), (from.AddHours(1), null, 0.5), (from.AddHours(1), null, 0.5), (to, null, 0.5));
        await _context.TempBasals.ExecuteUpdateAsync(s => s.SetProperty(t => t.Percent, -50).SetProperty(t => t.RateFromSchedule, true));

        var read = new List<TempBasal>();
        IReadOnlyList<TempBasal> page;
        do
        {
            page = await _repository.GetScheduleDerivedAsync(
                from, to, read.Count == 0 ? null : (read[^1].StartTimestamp, read[^1].Id), 2);
            read.AddRange(page);
        }
        while (page.Count == 2);

        read.Select(t => t.Id).Should().BeEquivalentTo(ids.Take(4));
    }

    [Fact]
    public async Task CreateAsync_ResendOnTheSameSyncKey_KeepsTheAutomaticStamp()
    {
        var start = DateTime.UtcNow;
        TempBasal Send(Dictionary<string, object?>? properties) => new()
        {
            StartTimestamp = start,
            Rate = 1.0,
            DataSource = "trio",
            SyncIdentifier = "sync-1",
            AdditionalProperties = properties,
        };

        await _repository.CreateAsync(Send(TempBasalAutomaticFlag.Keep(null, true)), WriteOrigin.Live);
        var stamped = await _repository.CreateAsync(Send(TempBasalAutomaticFlag.Keep(null, true)), WriteOrigin.Live);
        TempBasalAutomaticFlag.Of(stamped.AdditionalProperties).Should().BeTrue();

        var unstamped = await _repository.CreateAsync(Send(null), WriteOrigin.Live);
        TempBasalAutomaticFlag.Of(unstamped.AdditionalProperties).Should().BeTrue();
        (await _context.TempBasals.CountAsync()).Should().Be(1);
    }

    [Fact]
    public void AbsentFromSource_OnPostgres_BindsTheKeptLegacyIdsAsOneArray()
    {
        using var context = OfflineDbContext.Create();
        string[] keep = ["a", "b", "c"];

        var sql = TempBasalRepository.AbsentFromSource(
            context, "tandem-connector", DateTime.UtcNow.AddDays(-1), DateTime.UtcNow, keep).ToQueryString();

        sql.Should().MatchRegex(@"t\.legacy_id = ANY \(@\w+\)",
            "one text[] parameter keeps one statement for every kept-id count");
        sql.Should().NotContain("IN (");
    }

    [Fact]
    public async Task GetAbsentLegacyIdsAsync_NamesTheRowsTheReconcileWouldDelete()
    {
        var from = new DateTime(2026, 9, 20, 12, 0, 0, DateTimeKind.Utc);
        var ids = await SeedAsync(TenantA, [.. Enumerable.Range(-1, 9).Select(hour => (from.AddHours(hour), (DateTime?)null, 1.0))]);
        string?[] legacyIds = ["before", "first", "kept", null, "other-source", "deleted", "last", "after", null];
        var rows = _context.TempBasals.Where(t => ids.Contains(t.Id)).OrderBy(t => t.Timestamp).ToList();
        for (var i = 0; i < rows.Count; i++)
        {
            rows[i].LegacyId = legacyIds[i];
            rows[i].DataSource = legacyIds[i] == "other-source" ? "other" : "pump";
            rows[i].DeletedAt = legacyIds[i] == "deleted" ? from : null;
        }
        await _context.SaveChangesAsync();
        IReadOnlySet<string> keep = new HashSet<string> { "kept" };

        _actor.IsSystem = true;

        var absent = await _repository.GetAbsentLegacyIdsAsync("pump", from, from.AddHours(5), keep);

        absent.Should().BeEquivalentTo("first", "last");
        (await _repository.SoftDeleteAbsentBySourceAndDateRangeAsync("pump", from, from.AddHours(5), keep, from.AddDays(1), WriteOrigin.Live))
            .Should().Be(3, "the row without a legacy id goes too");
        (await _context.MutationAuditLog.AsNoTracking().SingleAsync(l => l.Action == "bulk_delete")).ChangesJson
            .Should().Contain($"data_source=pump;timestamp={from:O}..{from.AddHours(5):O}", "the summary names the window the source was reconciled over");
    }

    /// <summary>
    /// A sweep reports those of its rows from before the time clients are told of that upstream may hold a document for,
    /// however many it deletes, and no other.
    /// </summary>
    [Theory]
    [InlineData(5)]
    [InlineData(AuditedBulkDeleteExtensions.BroadcastMaterializationCap + 5)]
    public async Task SoftDeleteAbsentBySourceAndDateRangeAsync_ReportsTheRowsUpstreamMayHoldADocumentFor(int count)
    {
        var from = new DateTime(2026, 9, 20, 12, 0, 0, DateTimeKind.Utc);
        var ids = await SeedAsync(TenantA, [.. Enumerable.Range(0, count).Select(i => (from.AddSeconds(i), (DateTime?)null, 1.0))]);
        await _context.TempBasals.ExecuteUpdateAsync(u => u.SetProperty(t => t.DataSource, "pump"));
        await KeepSentAsync(ids[0], "sent-document");
        await KeepSentAsync(ids[1], WriteBackFingerprint.NoSendAccepted + "refused-document");
        await KeepSentAsync(ids[4], "kept-document");
        await _context.TempBasals.Where(t => t.Id == ids[4]).ExecuteUpdateAsync(u => u.SetProperty(t => t.LegacyId, "kept"));
        var (shared, alone) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        _context.LinkedRecords.AddRange(
            Link(shared, ids[2], primary: true), Link(shared, Guid.CreateVersion7(), primary: false), Link(alone, ids[3], primary: true));
        await _context.SaveChangesAsync();
        var changes = new Mock<IRecordChangePublisher>();
        List<RecordTypeChange> told = [];
        changes.Setup(c => c.PublishAsync(It.IsAny<RecordsChanged>(), It.IsAny<CancellationToken>()))
            .Callback((RecordsChanged batch, CancellationToken _) => told.AddRange(batch.Changes)).Returns(Task.CompletedTask);
        var repository = new TempBasalRepository(
            new TestNocturneDbContextFactory(_context), Mock.Of<IDuplicateLinker>(), new TestAuditActor(),
            NullLogger<TempBasalRepository>.Instance, changes.Object);

        (await repository.SoftDeleteAbsentBySourceAndDateRangeAsync("pump", from, from.AddHours(1), new HashSet<string> { "kept" }, from.AddDays(1), WriteOrigin.Live))
            .Should().Be(count - 1);

        var change = told.Should().ContainSingle().Subject;
        change.Origin.Should().Be(WriteOrigin.Backfill, "no client is told of the old rows of a sweep");
        change.Deleted.Cast<TempBasal>().Select(t => t.Id).Should().BeEquivalentTo([ids[0], ids[2]]);

        Task KeepSentAsync(Guid id, string kept) =>
            _context.TempBasals.Where(t => t.Id == id).ExecuteUpdateAsync(u => u.SetProperty(t => t.WriteBackSentFingerprint, kept));

        LinkedRecordEntity Link(Guid group, Guid record, bool primary) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantA,
            CanonicalId = group,
            RecordType = "tempbasal",
            RecordId = record,
            SourceTimestamp = 0,
            DataSource = "any",
            IsPrimary = primary,
        };
    }

    [Fact]
    public async Task SoftDeleteAbsentBySourceAndDateRangeAsync_NamesAnOldRowThatLastsUntilTheTimeClientsAreToldOf()
    {
        var from = new DateTime(2026, 9, 20, 12, 0, 0, DateTimeKind.Utc);
        const int Old = AuditedBulkDeleteExtensions.BroadcastMaterializationCap + 5;
        var ids = await SeedAsync(TenantA,
            [.. Enumerable.Range(0, Old).Select(i => (from.AddSeconds(i), (DateTime?)from.AddHours(i == 0 ? 20 : 1), 1.0))]);
        await _context.TempBasals.ExecuteUpdateAsync(u => u.SetProperty(t => t.DataSource, "pump"));
        var changes = new Mock<IRecordChangePublisher>();
        List<RecordTypeChange> told = [];
        changes.Setup(c => c.PublishAsync(It.IsAny<RecordsChanged>(), It.IsAny<CancellationToken>()))
            .Callback((RecordsChanged batch, CancellationToken _) => told.AddRange(batch.Changes)).Returns(Task.CompletedTask);
        var repository = new TempBasalRepository(
            new TestNocturneDbContextFactory(_context), Mock.Of<IDuplicateLinker>(), new TestAuditActor(),
            NullLogger<TempBasalRepository>.Instance, changes.Object);

        (await repository.SoftDeleteAbsentBySourceAndDateRangeAsync(
            "pump", from, from.AddHours(1), new HashSet<string>(), from.AddHours(10), WriteOrigin.Live)).Should().Be(Old);

        told.Where(change => change.Origin == WriteOrigin.Live).SelectMany(change => change.Deleted).Cast<TempBasal>()
            .Select(t => t.Id).Should().Equal(ids[0]);
    }

    [Fact]
    public async Task GetByLegacyIdsAsync_ReturnsTheLiveRowsUnderThoseIdsWhateverTheirRateKind()
    {
        var ids = await SeedAsync(TenantA,
            (new DateTime(2026, 9, 20, 12, 0, 0, DateTimeKind.Utc), null, 0.5),
            (new DateTime(2026, 9, 20, 13, 0, 0, DateTimeKind.Utc), null, 0.6),
            (new DateTime(2026, 9, 20, 14, 0, 0, DateTimeKind.Utc), null, 0.7));
        var rows = _context.TempBasals.Where(t => ids.Contains(t.Id)).OrderBy(t => t.Timestamp).ToList();
        rows[0].LegacyId = "absolute";
        rows[1].LegacyId = "percent";
        rows[1].Percent = -20;
        rows[2].LegacyId = "other";
        await _context.SaveChangesAsync();

        var found = await _repository.GetByLegacyIdsAsync(["absolute", "percent"]);

        found.Select(t => t.LegacyId).Should().BeEquivalentTo("absolute", "percent");
    }

    [Fact]
    public async Task GetDeliveriesAsync_ReadsWhatADeliveryNeeds_OfTheWindowAndSourcesAskedFor()
    {
        var from = new DateTime(2026, 9, 20, 12, 0, 0, DateTimeKind.Utc);
        var ids = await SeedAsync(TenantA,
            (from.AddHours(-1), null, 9), (from.AddHours(1), from.AddHours(2), 0.6), (from, null, 0.5), (from.AddHours(2), null, 0.7));
        var rows = _context.TempBasals.Where(t => ids.Contains(t.Id)).ToDictionary(t => t.Id);
        foreach (var (id, source) in ids.Zip(new[] { "a", "a", "b", null }))
            rows[id].DataSource = source;
        rows[ids[1]].Origin = nameof(TempBasalOrigin.Manual);
        rows[ids[1]].ScheduledRate = 0.8;
        rows[ids[1]].Device = "pump";
        rows[ids[1]].App = "uploader";
        rows[ids[1]].LegacyId = "legacy-1";
        rows[ids[1]].OriginEvidence = nameof(TempBasalOriginEvidence.OtherDevice);
        var device = new DeviceEntity { Id = Guid.CreateVersion7(), TenantId = TenantA, Category = "InsulinPump", Type = "pump", Serial = "1" };
        var snapshot = new ApsSnapshotEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantA,
            Timestamp = from,
            AidAlgorithm = "Loop",
            SysCreatedAt = from,
            SysUpdatedAt = from,
        };
        _context.AddRange(device, snapshot);
        await _context.SaveChangesAsync();
        rows[ids[1]].DeviceId = device.Id;
        rows[ids[1]].ApsSnapshotId = snapshot.Id;
        await _context.SaveChangesAsync();

        var all = (await _repository.GetDeliveriesAsync(from, from.AddHours(3), null)).ToList();
        var some = (await _repository.GetDeliveriesAsync(from, from.AddHours(3), ["a"])).ToList();

        all.Select(t => t.Rate).Should().Equal(0.5, 0.6, 0.7);
        var temp = some.Should().ContainSingle().Subject;
        (temp.Id, temp.StartTimestamp, temp.EndTimestamp).Should().Be((ids[1], from.AddHours(1), (DateTime?)from.AddHours(2)));
        (temp.Origin, temp.ScheduledRate, temp.Device).Should().Be((TempBasalOrigin.Manual, (double?)0.8, (string?)"pump"));
        temp.DataSource.Should().Be("a");
        temp.DeviceId.Should().Be(device.Id);
        temp.App.Should().Be("uploader");
        temp.LegacyId.Should().Be("legacy-1");
        temp.OriginEvidence.Should().Be(TempBasalOriginEvidence.OtherDevice);
        temp.ApsSnapshotId.Should().Be(snapshot.Id);
    }
}
