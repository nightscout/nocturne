using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>
/// Covers the tenant LastReadingAt maintenance in <see cref="SensorGlucoseRepository"/>. The
/// column is the alert sweep's and tenant overview's cheap "when did CGM data last arrive"
/// signal, and it used to be written only by the connector publish path — tenants whose glucose
/// arrived via direct uploader POSTs (Trio, xDrip) kept a NULL forever, reading as "no data
/// ever" to the staleness evaluators. Maintaining it at the repository chokepoint covers every
/// write path; advance-only semantics keep a backfill of old history from moving it backwards
/// or a re-upload from regressing it.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
[Trait("Category", "SensorGlucose")]
public class SensorGlucoseRepositoryLastReadingTests : IDisposable
{
    private static readonly Guid TestTenantId = Guid.Parse("00000000-0000-0000-0000-000000000002");
    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 8, 2, 0, 0, 0, TimeSpan.Zero));
    private readonly SensorGlucoseRepository _repo;

    public SensorGlucoseRepositoryLastReadingTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TestTenantId);

        _context = _db.CreateContext();

        _repo = new SensorGlucoseRepository(
            new TestNocturneDbContextFactory(_context),
            new Mock<IDuplicateLinker>().Object,
            new TestAuditActor(),
            NullLogger<SensorGlucoseRepository>.Instance, _clock);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private static SensorGlucose Reading(DateTime timestamp, double mgdl = 120) => new()
    {
        Mgdl = mgdl,
        Timestamp = timestamp,
        DataSource = "test-source",
    };

    private DateTime? TenantLastReading()
    {
        _context.ChangeTracker.Clear();
        return _context.Tenants.AsNoTracking().Single(t => t.Id == TestTenantId).LastReadingAt;
    }

    [Fact]
    public async Task BulkCreateAsync_AdvancesLastReadingAt_ToTheNewestReadingTimestamp()
    {
        var newest = new DateTime(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc);

        await _repo.BulkCreateAsync(
            [Reading(newest.AddMinutes(-10)), Reading(newest), Reading(newest.AddMinutes(-5))],
            WriteOrigin.Live);

        TenantLastReading().Should().Be(newest);
    }

    [Fact]
    public async Task BulkCreateAsync_NeverMovesLastReadingAtBackwards()
    {
        // A backfill of old history (or a late-arriving out-of-order batch) must not make a
        // currently-silent sensor look like it stopped even earlier — or a live one look stale.
        var current = new DateTime(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc);
        await _repo.BulkCreateAsync([Reading(current)], WriteOrigin.Live);

        await _repo.BulkCreateAsync(
            [Reading(current.AddYears(-1)), Reading(current.AddMonths(-6))],
            WriteOrigin.Backfill);

        TenantLastReading().Should().Be(current);
    }

    [Fact]
    public async Task CreateAsync_AdvancesLastReadingAt()
    {
        var timestamp = new DateTime(2026, 8, 1, 12, 5, 0, DateTimeKind.Utc);

        await _repo.CreateAsync(Reading(timestamp), WriteOrigin.Live);

        TenantLastReading().Should().Be(timestamp);
    }

    [Fact]
    public async Task CreateAsync_SyncIdUpsertOfTheNewestReading_AdvancesLastReadingAt()
    {
        // A connector replay of the newest reading is still an arrival.
        var timestamp = new DateTime(2026, 8, 1, 12, 10, 0, DateTimeKind.Utc);
        var first = Reading(timestamp);
        first.SyncIdentifier = "sync-1";
        await _repo.CreateAsync(first, WriteOrigin.Live);
        _context.ChangeTracker.Clear();

        var replay = Reading(timestamp);
        replay.SyncIdentifier = "sync-1";
        replay.Mgdl = 121;
        await _repo.CreateAsync(replay, WriteOrigin.Live);

        TenantLastReading().Should().Be(timestamp);
    }

    private Task WriteAsync(bool bulk, params DateTime[] timestamps) =>
        bulk
            ? _repo.BulkCreateAsync([.. timestamps.Select(t => Reading(t))], WriteOrigin.Live)
            : _repo.CreateAsync(Reading(timestamps.Single()), WriteOrigin.Live);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReadingFarAheadAlone_LeavesLastReadingAt(bool bulk)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        var last = now.AddMinutes(-40);
        await _repo.CreateAsync(Reading(last), WriteOrigin.Live);

        await WriteAsync(bulk, now.AddHours(3));

        TenantLastReading().Should().Be(last);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReadingFarAheadAlone_LeavesATenantWithNoReadingsWithNone(bool bulk)
    {
        await WriteAsync(bulk, _clock.GetUtcNow().UtcDateTime.AddHours(3));

        TenantLastReading().Should().BeNull();
    }

    [Fact]
    public async Task AReadingFarAheadBesideACurrentOne_AdvancesToTheCurrentOne()
    {
        var now = _clock.GetUtcNow().UtcDateTime;

        await WriteAsync(bulk: true, now.AddMinutes(-2), now.AddHours(3));

        TenantLastReading().Should().Be(now.AddMinutes(-2));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReadingAheadWithinTheTolerance_AdvancesToTheClock(bool bulk)
    {
        var now = _clock.GetUtcNow().UtcDateTime;

        await WriteAsync(bulk, now.AddMinutes(4));

        TenantLastReading().Should().Be(now);
    }

    [Fact]
    public async Task TheLatestCredibleTimeIsTheLastThatAdvancesLastReadingAt()
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        var bound = DeviceClockSkew.LatestCredible(now);

        await WriteAsync(bulk: false, bound.AddMilliseconds(1));
        TenantLastReading().Should().BeNull();

        await WriteAsync(bulk: false, bound);
        TenantLastReading().Should().Be(now);
    }
}
