using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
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

    public TempBasalRepositoryTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantA, "tenant-a")
            .SeedTenant(TenantB, "tenant-b");

        _context = _db.CreateContext();
        _repository = new TempBasalRepository(
            new TestNocturneDbContextFactory(_context),
            new Mock<IDuplicateLinker>().Object,
            new TestAuditActor(),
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

    [Fact]
    public async Task GetActiveAtAsync_returns_null_when_no_rows()
    {
        var result = await _repository.GetActiveAtAsync(
            new DateTime(2026, 4, 30, 12, 0, 0, DateTimeKind.Utc),
            CancellationToken.None);

        result.Should().BeNull();
    }

    [Fact]
    public async Task GetActiveAtAsync_returns_active_temp()
    {
        var start = new DateTime(2026, 4, 30, 11, 0, 0, DateTimeKind.Utc);
        var end = new DateTime(2026, 4, 30, 12, 0, 0, DateTimeKind.Utc);
        await SeedAsync(TenantA, (start, end, 1.5));

        var result = await _repository.GetActiveAtAsync(
            new DateTime(2026, 4, 30, 11, 30, 0, DateTimeKind.Utc),
            CancellationToken.None);

        result.Should().NotBeNull();
        result!.Rate.Should().Be(1.5);
    }

    [Fact]
    public async Task GetActiveAtAsync_returns_open_ended_temp()
    {
        var start = new DateTime(2026, 4, 30, 11, 0, 0, DateTimeKind.Utc);
        await SeedAsync(TenantA, (start, null, 0.8));

        var result = await _repository.GetActiveAtAsync(
            new DateTime(2026, 4, 30, 23, 0, 0, DateTimeKind.Utc),
            CancellationToken.None);

        result.Should().NotBeNull();
        result!.Rate.Should().Be(0.8);
    }

    [Fact]
    public async Task GetActiveAtAsync_returns_null_when_gap_between_temps()
    {
        await SeedAsync(TenantA,
            (new DateTime(2026, 4, 30, 9, 0, 0, DateTimeKind.Utc), new DateTime(2026, 4, 30, 10, 0, 0, DateTimeKind.Utc), 1.0),
            (new DateTime(2026, 4, 30, 13, 0, 0, DateTimeKind.Utc), new DateTime(2026, 4, 30, 14, 0, 0, DateTimeKind.Utc), 1.5));

        var result = await _repository.GetActiveAtAsync(
            new DateTime(2026, 4, 30, 12, 0, 0, DateTimeKind.Utc),
            CancellationToken.None);

        result.Should().BeNull();
    }

    [Fact]
    public async Task GetActiveAtAsync_picks_most_recent_when_overlapping()
    {
        await SeedAsync(TenantA,
            (new DateTime(2026, 4, 30, 9, 0, 0, DateTimeKind.Utc), new DateTime(2026, 4, 30, 13, 0, 0, DateTimeKind.Utc), 1.0),
            (new DateTime(2026, 4, 30, 11, 0, 0, DateTimeKind.Utc), new DateTime(2026, 4, 30, 14, 0, 0, DateTimeKind.Utc), 2.5));

        var result = await _repository.GetActiveAtAsync(
            new DateTime(2026, 4, 30, 12, 0, 0, DateTimeKind.Utc),
            CancellationToken.None);

        result!.Rate.Should().Be(2.5);
    }

    [Fact]
    public async Task GetActiveAtAsync_end_is_exclusive()
    {
        var start = new DateTime(2026, 4, 30, 11, 0, 0, DateTimeKind.Utc);
        var end = new DateTime(2026, 4, 30, 12, 0, 0, DateTimeKind.Utc);
        await SeedAsync(TenantA, (start, end, 1.5));

        // 'at' equal to end: not active (end is exclusive per StartTimestamp <= at < EndTimestamp)
        var result = await _repository.GetActiveAtAsync(end, CancellationToken.None);

        result.Should().BeNull();
    }

    [Fact]
    public async Task GetActiveAtAsync_respects_tenant_isolation()
    {
        var start = new DateTime(2026, 4, 30, 11, 0, 0, DateTimeKind.Utc);
        var end = new DateTime(2026, 4, 30, 12, 0, 0, DateTimeKind.Utc);
        // Seed both tenants: prove TenantB row is rejected AND TenantA row still surfaces.
        await SeedAsync(TenantB, (start, end, 9.0));
        await SeedAsync(TenantA, (start, end, 1.5));

        var result = await _repository.GetActiveAtAsync(
            new DateTime(2026, 4, 30, 11, 30, 0, DateTimeKind.Utc),
            CancellationToken.None);

        result.Should().NotBeNull();
        result!.Rate.Should().Be(1.5);
    }

    [Fact]
    public async Task GetActiveAtAsync_excludes_non_primary_linked_records()
    {
        // Two overlapping windows; the more-recent one is a non-primary duplicate of the older.
        // Result must be the primary (older) row, not the non-primary.
        var olderStart = new DateTime(2026, 4, 30, 9, 0, 0, DateTimeKind.Utc);
        var olderEnd = new DateTime(2026, 4, 30, 13, 0, 0, DateTimeKind.Utc);
        var newerStart = new DateTime(2026, 4, 30, 11, 0, 0, DateTimeKind.Utc);
        var newerEnd = new DateTime(2026, 4, 30, 14, 0, 0, DateTimeKind.Utc);

        var ids = await SeedAsync(TenantA,
            (olderStart, olderEnd, 1.0),
            (newerStart, newerEnd, 2.5));

        await DuplicateGroups.LinkAsync(_context, RecordType.TempBasal, ids[0], ids[1]);

        var result = await _repository.GetActiveAtAsync(
            new DateTime(2026, 4, 30, 12, 0, 0, DateTimeKind.Utc),
            CancellationToken.None);

        result.Should().NotBeNull();
        result!.Rate.Should().Be(1.0);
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

        var absent = await _repository.GetAbsentLegacyIdsAsync("pump", from, from.AddHours(5), keep);

        absent.Should().BeEquivalentTo("first", "last");
        (await _repository.SoftDeleteAbsentBySourceAndDateRangeAsync("pump", from, from.AddHours(5), keep))
            .Should().Be(3, "the row without a legacy id goes too");
        (await _context.MutationAuditLog.AsNoTracking().SingleAsync(l => l.Action == "bulk_delete")).ChangesJson
            .Should().Contain($"data_source=pump;timestamp={from:O}..{from.AddHours(5):O}", "the summary names the window the source was reconciled over");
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
        temp.DeviceId.Should().Be(device.Id);
        temp.App.Should().Be("uploader");
        temp.LegacyId.Should().Be("legacy-1");
        temp.OriginEvidence.Should().Be(TempBasalOriginEvidence.OtherDevice);
        temp.ApsSnapshotId.Should().Be(snapshot.Id);
    }
}
