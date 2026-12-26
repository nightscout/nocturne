using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Nocturne.Core.Contracts.V4;
using BolusType = Nocturne.Core.Models.V4.BolusType;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
[Trait("Category", "Bolus")]
public class BolusRepositoryTests : IDisposable
{
    private static readonly Guid TestTenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly Mock<IDuplicateLinker> _linker;
    private readonly BolusRepository _repo;

    public BolusRepositoryTests()
    {
        // Create in-memory SQLite database for testing — mirrors the pattern in
        // TreatmentRepositoryTests so partial unique indexes (e.g. on
        // (tenant_id, data_source, sync_identifier)) are enforced end-to-end.
        _db = TestDbContextFactory.CreateSqliteWithTenant(TestTenantId);

        _context = _db.CreateContext();
        _context.TenantId = TestTenantId;

        _linker = new Mock<IDuplicateLinker>();

        _repo = new BolusRepository(
            new TestNocturneDbContextFactory(_context),
            _linker.Object,
            new TestAuditActor(),
            NullLogger<BolusRepository>.Instance);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task CreateAsync_WithExistingSyncIdentifier_UpdatesInPlace()
    {
        // Arrange: seed a Bolus with DataSource="aaps", SyncIdentifier="sync-1", Insulin=5.0
        var timestamp = DateTime.UtcNow;
        var first = await _repo.CreateAsync(new Bolus
        {
            Timestamp = timestamp,
            DataSource = "aaps",
            SyncIdentifier = "sync-1",
            Insulin = 5.0,
        }, WriteOrigin.Live);

        // Act: Create again with same (DataSource, SyncIdentifier), different Insulin
        var second = await _repo.CreateAsync(new Bolus
        {
            Timestamp = timestamp,
            DataSource = "aaps",
            SyncIdentifier = "sync-1",
            Insulin = 6.4,  // updated delivered value
        }, WriteOrigin.Live);

        // Assert: same Id, new payload, only one row exists
        second.Id.Should().Be(first.Id);
        second.Insulin.Should().Be(6.4);
        var count = await _context.Boluses.CountAsync();
        count.Should().Be(1);
    }

    [Fact]
    public async Task ExtendedRunningAt_AreTheExtendedOnesThatStartedBeforeItAndRunPastIt()
    {
        var at = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
        async Task Store(string name, int minutesBefore, BolusType? type, double? duration, double? immediate = null) =>
            await _repo.CreateAsync(new Bolus
            {
                Timestamp = at.AddMinutes(-minutesBefore),
                Insulin = 4,
                BolusType = type,
                Duration = duration,
                ImmediateInsulin = immediate,
                DataSource = "pump",
                SyncIdentifier = name,
            }, WriteOrigin.Live);
        await Store("dual", 100, BolusType.Dual, 120, immediate: 1.5);
        await Store("square", 700, BolusType.Square, 720);
        await Store("ended", 100, BolusType.Square, 100);
        await Store("starts then", 0, BolusType.Square, 120);
        await Store("starts later", -10, BolusType.Square, 120);
        await Store("not extended", 100, null, 120);
        await Store("normal", 100, BolusType.Normal, 120);
        await Store("no duration", 100, BolusType.Square, null);

        var running = (await _repo.GetExtendedRunningAtAsync(at)).ToList();

        running.Select(b => b.SyncIdentifier).Should().Equal("square", "dual");
        running[1].ImmediateInsulin.Should().Be(1.5);

        (await _repo.GetExtendedStartedWithinAsync(at.AddMinutes(-100), at)).Select(b => b.SyncIdentifier)
            .Should().BeEquivalentTo("dual", "ended", "no duration", "starts then");
    }

    [Fact]
    public async Task CreateAsync_WithExistingSyncIdentifier_UpdatesThePartGivenAtOnce()
    {
        var bolus = new Bolus { Timestamp = DateTime.UtcNow, DataSource = "pump", SyncIdentifier = "s", Insulin = 4, BolusType = BolusType.Dual };
        await _repo.CreateAsync(bolus, WriteOrigin.Live);
        bolus.ImmediateInsulin = 1.5;

        (await _repo.CreateAsync(bolus, WriteOrigin.Live)).ImmediateInsulin.Should().Be(1.5);
    }

    [Fact]
    public async Task CreateAsync_WithoutSyncIdentifier_DoesNotDedupe()
    {
        var timestamp = DateTime.UtcNow;
        await _repo.CreateAsync(new Bolus { Timestamp = timestamp, Insulin = 5.0 }, WriteOrigin.Live);
        await _repo.CreateAsync(new Bolus { Timestamp = timestamp, Insulin = 5.0 }, WriteOrigin.Live);

        var count = await _context.Boluses.CountAsync();
        count.Should().Be(2);
    }

    [Fact]
    public async Task GetLatestTimestampAsync_IsScopedToSource()
    {
        // Regression: the per-source watermark must ignore other sources. connector-a's latest is
        // older than connector-b's; a tenant-global latest would resume connector-a from b's clock
        // and silently skip connector-a's backfill.
        var aOld = new DateTime(2026, 1, 10, 0, 0, 0, DateTimeKind.Utc);
        var aLatest = new DateTime(2026, 1, 12, 0, 0, 0, DateTimeKind.Utc);
        var bNewer = new DateTime(2026, 1, 20, 0, 0, 0, DateTimeKind.Utc);

        await _repo.CreateAsync(new Bolus { Timestamp = aOld, Insulin = 1.0, DataSource = "connector-a" }, WriteOrigin.Live);
        await _repo.CreateAsync(new Bolus { Timestamp = aLatest, Insulin = 2.0, DataSource = "connector-a" }, WriteOrigin.Live);
        await _repo.CreateAsync(new Bolus { Timestamp = bNewer, Insulin = 3.0, DataSource = "connector-b" }, WriteOrigin.Live);

        (await _repo.GetLatestTimestampAsync("connector-a", DateTime.MaxValue)).Should().Be(aLatest);
        (await _repo.GetLatestTimestampAsync(null, DateTime.MaxValue)).Should().Be(bNewer, "a null source returns the tenant-wide latest");
    }

    [Fact]
    public async Task GetLatestTimestampAsync_IsTheNewestAtOrBeforeTheBound()
    {
        var real = new DateTime(2026, 11, 16, 0, 0, 0, DateTimeKind.Utc);
        var ahead = new DateTime(2027, 1, 4, 19, 50, 0, DateTimeKind.Utc);
        await _repo.CreateAsync(new Bolus { Timestamp = real.AddDays(-1), Insulin = 1.0, DataSource = "connector-a" }, WriteOrigin.Live);
        await _repo.CreateAsync(new Bolus { Timestamp = real, Insulin = 2.0, DataSource = "connector-a" }, WriteOrigin.Live);
        await _repo.CreateAsync(new Bolus { Timestamp = ahead, Insulin = 3.0, DataSource = "connector-a" }, WriteOrigin.Live);

        (await _repo.GetLatestTimestampAsync("connector-a", real.AddDays(18))).Should().Be(real);
        (await _repo.GetLatestTimestampAsync("connector-a", real)).Should().Be(real, "the bound is inclusive");
        (await _repo.GetLatestTimestampAsync("connector-a", real.AddDays(-2))).Should().BeNull();
    }

    [Fact]
    public async Task GetLatestTimestampAsync_ReturnsNull_WhenNoRecordsForSource()
    {
        await _repo.CreateAsync(new Bolus { Timestamp = DateTime.UtcNow, Insulin = 1.0, DataSource = "connector-b" }, WriteOrigin.Live);

        (await _repo.GetLatestTimestampAsync("connector-a", DateTime.MaxValue)).Should().BeNull();
    }

    [Fact]
    public async Task CreateAsync_WithoutDataSource_DoesNotDedupe()
    {
        // SyncIdentifier alone is not enough — needs DataSource scoping.
        var timestamp = DateTime.UtcNow;
        await _repo.CreateAsync(new Bolus { Timestamp = timestamp, SyncIdentifier = "sync-1", Insulin = 5.0 }, WriteOrigin.Live);
        await _repo.CreateAsync(new Bolus { Timestamp = timestamp, SyncIdentifier = "sync-1", Insulin = 5.0 }, WriteOrigin.Live);

        var count = await _context.Boluses.CountAsync();
        count.Should().Be(2);
    }

    [Fact]
    public async Task CreateAsync_WithSameSyncIdentifierDifferentDataSource_InsertsBoth()
    {
        var timestamp = DateTime.UtcNow;
        await _repo.CreateAsync(new Bolus
        {
            Timestamp = timestamp,
            DataSource = "aaps",
            SyncIdentifier = "sync-1",
            Insulin = 5.0,
        }, WriteOrigin.Live);
        await _repo.CreateAsync(new Bolus
        {
            Timestamp = timestamp,
            DataSource = "loop",
            SyncIdentifier = "sync-1",
            Insulin = 5.0,
        }, WriteOrigin.Live);

        var count = await _context.Boluses.CountAsync();
        count.Should().Be(2);
    }

    [Fact]
    public async Task BulkCreateAsync_WithDuplicateSyncIdentifierInBatch_DeduplicatesByUpsert()
    {
        var timestamp = DateTime.UtcNow;
        // Seed an existing record
        var existing = await _repo.CreateAsync(new Bolus
        {
            Timestamp = timestamp,
            DataSource = "aaps",
            SyncIdentifier = "sync-1",
            Insulin = 5.0,
        }, WriteOrigin.Live);

        // Bulk insert with one colliding SyncIdentifier + one new
        var results = (await _repo.BulkCreateAsync(new[]
        {
            new Bolus { Timestamp = timestamp, DataSource = "aaps", SyncIdentifier = "sync-1", Insulin = 6.4 },
            new Bolus { Timestamp = timestamp, DataSource = "aaps", SyncIdentifier = "sync-2", Insulin = 3.0 },
        }, WriteOrigin.Live)).ToList();

        results.Should().HaveCount(2);
        var dbCount = await _context.Boluses.CountAsync();
        dbCount.Should().Be(2);  // existing updated + one new = 2 rows

        // Original row was updated in place
        var updated = await _context.Boluses.FindAsync(existing.Id);
        updated!.Insulin.Should().Be(6.4);

        // The returned enumerable contains the updated row with the new payload
        results.Should().ContainSingle(r => r.Id == existing.Id && r.Insulin == 6.4);
        // And the new insert
        results.Should().ContainSingle(r => r.SyncIdentifier == "sync-2" && r.Insulin == 3.0);

        // The updated-in-place row is not handed to deduplication; only the insert is
        _linker.Verify(
            d => d.DeduplicateBatchAsync(
                RecordType.Bolus,
                It.Is<IReadOnlyList<DeduplicationInput>>(inputs =>
                    inputs.All(i => i.RecordId != existing.Id)),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task BulkCreateAsync_WithIntraBatchSyncIdentifierCollision_DeduplicatesToLatest()
    {
        // Two records in the same batch with the same (DataSource, SyncIdentifier) — last wins.
        var timestamp = DateTime.UtcNow;
        var results = await _repo.BulkCreateAsync(new[]
        {
            new Bolus { Timestamp = timestamp, DataSource = "aaps", SyncIdentifier = "sync-1", Insulin = 5.0 },
            new Bolus { Timestamp = timestamp, DataSource = "aaps", SyncIdentifier = "sync-1", Insulin = 6.4 },
        }, WriteOrigin.Live);

        var dbCount = await _context.Boluses.CountAsync();
        dbCount.Should().Be(1);
        var only = await _context.Boluses.FirstAsync();
        only.Insulin.Should().Be(6.4);
    }

    [Fact]
    public async Task GetAlgorithmTimesAsync_ReadsTheAlgorithmBolusesOfTheWindowAndSourcesAskedFor()
    {
        var from = new DateTime(2026, 9, 20, 12, 0, 0, DateTimeKind.Utc);
        foreach (var (hours, kind, source) in new[]
                 {
                     (-1, BolusKind.Algorithm, "a"), (2, BolusKind.Algorithm, "b"), (1, BolusKind.Algorithm, "a"), (1, BolusKind.Manual, "a"),
                 })
            await _repo.CreateAsync(new Bolus { Timestamp = from.AddHours(hours), Insulin = 1, Kind = kind, DataSource = source }, WriteOrigin.Live);

        (await _repo.GetAlgorithmTimesAsync(from, from.AddHours(3), null)).Should().Equal(from.AddHours(1), from.AddHours(2));
        (await _repo.GetAlgorithmTimesAsync(from, from.AddHours(3), ["a"])).Should().Equal(from.AddHours(1));
    }
}
