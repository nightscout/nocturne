using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
public class PumpSnapshotRepositoryTests : IDisposable
{
    private static readonly Guid TenantA = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid TenantB = Guid.Parse("00000000-0000-0000-0000-000000000002");

    private readonly NocturneDbContext _context;
    private readonly PumpSnapshotRepository _repository;

    public PumpSnapshotRepositoryTests()
    {
        _context = TestDbContextFactory.CreateInMemoryContext();
        _context.TenantId = TenantA;
        _repository = new PumpSnapshotRepository(new TestNocturneDbContextFactory(_context), new SystemAuditContext(), NullLogger<PumpSnapshotRepository>.Instance);
    }

    public void Dispose()
    {
        _context.Dispose();
        GC.SuppressFinalize(this);
    }

    private async Task SeedAsync(Guid tenantId, params (DateTime ts, int? batteryPercent)[] rows)
    {
        foreach (var (ts, battery) in rows)
        {
            _context.PumpSnapshots.Add(new PumpSnapshotEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                Timestamp = ts,
                UtcOffset = 0,
                BatteryPercent = battery,
                SysCreatedAt = DateTime.UtcNow,
                SysUpdatedAt = DateTime.UtcNow,
            });
        }
        await _context.SaveChangesAsync();
    }

    private async Task SeedSourceAsync(Guid tenantId, params (DateTime ts, string? source)[] rows)
    {
        foreach (var (ts, source) in rows)
        {
            _context.PumpSnapshots.Add(new PumpSnapshotEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                Timestamp = ts,
                UtcOffset = 0,
                DataSource = source,
                SysCreatedAt = DateTime.UtcNow,
                SysUpdatedAt = DateTime.UtcNow,
            });
        }
        await _context.SaveChangesAsync();
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(null, false)]
    public async Task GetArrivalsAsync_names_a_snapshot_delivering_only_when_it_says_so(bool? suspended, bool delivering)
    {
        var t = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
        _context.PumpSnapshots.Add(new PumpSnapshotEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantA,
            Timestamp = t,
            Suspended = suspended,
            SysCreatedAt = t,
            SysUpdatedAt = t,
        });
        await _context.SaveChangesAsync();

        (await _repository.GetArrivalsAsync(t, null, 10)).Should().ContainSingle().Which.Delivering.Should().Be(delivering);
    }

    [Fact]
    public async Task GetPageAfterAsync_reads_each_snapshot_once_by_date_then_id_through_the_bound()
    {
        var t = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
        await SeedAsync(TenantA,
            (t.AddHours(-1), 1), (t, 2), (t.AddMinutes(5), 3), (t.AddMinutes(5), 4), (t.AddMinutes(10), 5), (t.AddMinutes(15), 6));

        var read = new List<(DateTime At, int? Battery)>();
        var after = (At: t, Id: Guid.Empty);
        while (await _repository.GetPageAfterAsync(after, t.AddMinutes(10), 2) is { Count: > 0 } page)
        {
            page.Count.Should().BeLessThanOrEqualTo(2);
            read.AddRange(page.Select(p => (p.Timestamp, p.BatteryPercent)));
            after = (page[^1].Timestamp, page[^1].Id);
        }

        read.Select(r => r.Battery).Should().BeEquivalentTo(new int?[] { 2, 3, 4, 5 });
        read.Select(r => r.At).Should().BeInAscendingOrder();
    }

    [Fact]
    public async Task GetPageAfterAsync_reads_only_the_snapshots_stored_by_the_bound()
    {
        var t = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
        var ids = await SeedStoredAsync(
            (t, t.AddMinutes(1)), (t.AddMinutes(5), t.AddMinutes(30)), (t.AddMinutes(10), t.AddMinutes(20)),
            (t.AddMinutes(15), t.AddMinutes(21)));

        var read = await _repository.GetPageAfterAsync((t, Guid.Empty), t.AddMinutes(15), 9, storedBy: t.AddMinutes(20));

        read.Select(p => p.Id).Should().Equal(ids[0], ids[2]);
    }

    [Fact]
    public async Task GetByIdsPastClampAsync_reads_only_the_snapshots_asked_for()
    {
        var t = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
        var ids = await SeedStoredAsync((t, t), (t.AddMinutes(5), t), (t.AddMinutes(10), t));

        var read = await _repository.GetByIdsPastClampAsync([ids[0], ids[2]]);

        read.Select(p => p.Id).Should().BeEquivalentTo([ids[0], ids[2]]);
    }

    [Fact]
    public async Task GetTimelineAsync_reads_the_window_with_the_newest_before_it_and_the_first_after_it()
    {
        var t = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
        await SeedAsync(TenantA,
            (t.AddHours(-3), null), (t.AddHours(-2), null), (t, null), (t.AddHours(1), null), (t.AddHours(2), null), (t.AddHours(3), null));

        var timeline = await _repository.GetTimelineAsync(t, t.AddHours(1));

        timeline.Select(p => p.Timestamp).Should().BeEquivalentTo([t.AddHours(-2), t, t.AddHours(1), t.AddHours(2)]);
    }

    [Fact]
    public async Task GetTimelineAsync_given_storedBy_reads_only_the_snapshots_stored_by_then()
    {
        var t = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
        var storedBy = t.AddDays(1);
        await SeedStoredAsync(
            (t.AddHours(-2), storedBy), (t.AddHours(-1), storedBy.AddSeconds(1)),
            (t, storedBy), (t.AddMinutes(30), storedBy.AddSeconds(1)),
            (t.AddHours(1), storedBy.AddSeconds(1)), (t.AddHours(2), storedBy));

        var timeline = await _repository.GetTimelineAsync(t, t.AddMinutes(30), storedBy);

        timeline.Select(p => p.Timestamp).Should().BeEquivalentTo([t.AddHours(-2), t, t.AddHours(2)]);
    }

    [Fact]
    public async Task GetTimelineAsync_reads_every_snapshot_at_the_latest_date_before_and_the_first_date_after()
    {
        var t = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
        var ids = await SeedStoredAsync(
            (t.AddHours(-2), t), (t.AddHours(-1), t), (t.AddHours(-1), t), (t, t), (t.AddHours(1), t),
            (t.AddHours(1), t), (t.AddHours(2), t));

        var timeline = await _repository.GetTimelineAsync(t, t);

        timeline.Select(p => p.Id).Should().BeEquivalentTo([ids[1], ids[2], ids[3], ids[4], ids[5]]);
    }

    [Fact]
    public async Task GetFirstDeliveringAfterAsync_reads_the_first_snapshot_that_says_delivering_after_each_time()
    {
        var t = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
        var ids = await SeedStoredAsync(
            (t, true, t), (t.AddMinutes(5), true, t), (t.AddMinutes(10), null, t), (t.AddMinutes(15), false, t),
            (t.AddMinutes(20), true, t), (t.AddMinutes(30), false, t));

        var read = await _repository.GetFirstDeliveringAfterAsync(
            [t, t.AddMinutes(10), t.AddMinutes(10), t.AddMinutes(20), t.AddMinutes(40)], []);

        read.Select(p => p.Id).Should().BeEquivalentTo([ids[3], ids[5]]);
    }

    [Fact]
    public async Task GetFirstDeliveringAfterAsync_of_snapshots_dated_together_reads_the_lower_id()
    {
        var t = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
        var ids = await SeedStoredAsync((t.AddMinutes(10), false, t), (t.AddMinutes(10), false, t));

        var read = await _repository.GetFirstDeliveringAfterAsync([t], []);

        read.Should().ContainSingle().Which.Id.Should().Be(ids.Min());
    }

    [Fact]
    public async Task GetFirstDeliveringAfterAsync_reads_only_the_snapshots_stored_by_the_time_given()
    {
        var t = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
        var ids = await SeedStoredAsync((t.AddMinutes(10), false, t.AddMinutes(30)), (t.AddMinutes(20), false, t.AddMinutes(20)));

        var read = await _repository.GetFirstDeliveringAfterAsync([t], [], storedBy: t.AddMinutes(20));

        read.Should().ContainSingle().Which.Id.Should().Be(ids[1]);
    }

    [Fact]
    public async Task GetFirstDeliveringAfterAsync_asked_for_no_time_reads_nothing()
    {
        var t = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
        await SeedStoredAsync((t, false, t));

        (await _repository.GetFirstDeliveringAfterAsync([], [])).Should().BeEmpty();
    }

    [Fact]
    public async Task GetFirstDeliveringAfterAsync_reads_past_the_snapshots_it_is_told_to_leave_out()
    {
        var t = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
        var ids = await SeedStoredAsync((t.AddMinutes(10), false, t), (t.AddMinutes(20), false, t));

        var read = await _repository.GetFirstDeliveringAfterAsync([t], [ids[0]]);

        read.Should().ContainSingle().Which.Id.Should().Be(ids[1]);
    }

    [Fact]
    public async Task GetNearestReportingAsync_reads_past_the_snapshots_that_do_not_say()
    {
        var t = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
        var ids = await SeedStoredAsync(
            (t.AddHours(-3), false, t), (t.AddHours(-2), true, t), (t.AddHours(-2), false, t), (t.AddHours(-1), null, t),
            (t, true, t), (t.AddHours(1), null, t), (t.AddHours(2), false, t.AddHours(9)), (t.AddHours(3), true, t),
            (t.AddHours(4), false, t));

        var both = await _repository.GetNearestReportingAsync(t, t, storedBy: t.AddHours(5));
        var before = await _repository.GetNearestReportingAsync(t, null);
        var after = await _repository.GetNearestReportingAsync(null, t);

        both.Select(p => p.Id).Should().BeEquivalentTo([ids[1], ids[2], ids[7]]);
        before.Select(p => p.Id).Should().BeEquivalentTo([ids[1], ids[2]]);
        after.Select(p => p.Id).Should().BeEquivalentTo([ids[6]]);
    }

    /// <summary>
    /// A suspended status, one five minutes later that does not say, and one more: only a later one dated and stored past
    /// the expiry, whatever it says, gives the first of the two.
    /// </summary>
    [Theory]
    [InlineData(25, 25, null, true)]
    [InlineData(24, 25, null, false)]
    [InlineData(25, 1, null, false)]
    [InlineData(25, 25, false, true)]
    [InlineData(25, 25, true, true)]
    [InlineData(24, 25, false, false)]
    public async Task GetFirstOfSilenceAsync_reads_the_first_snapshot_after_a_status_nothing_confirmed_in_time(
        int dated, int stored, bool? suspended, bool found)
    {
        var t = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
        var ids = await SeedStoredAsync(
            (t, true, t), (t.AddMinutes(5), null, t), (t.AddHours(dated), suspended, t.AddHours(stored)));

        var first = await _repository.GetFirstOfSilenceAsync(t, t.AddHours(24));

        first?.Id.Should().Be(ids[1]);
        (first is not null).Should().Be(found);
        (await _repository.GetFirstOfSilenceAsync(t, t.AddHours(24), storedBy: t.AddHours(2))).Should().BeNull();
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task GetFirstOfSilenceAsync_reads_nothing_when_a_status_between_says(bool? between, bool found)
    {
        var t = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
        await SeedStoredAsync((t, true, t), (t.AddHours(20), between, t.AddHours(20)), (t.AddHours(30), false, t.AddHours(30)));

        (await _repository.GetFirstOfSilenceAsync(t, t.AddHours(24)) is not null).Should().Be(found);
    }

    /// <summary>
    /// A repeated suspended status can expire the one before it, or, stored after a delivering one dated later, be the one
    /// that one ends: each of those stored one by one too. One stored before every later one can do neither.
    /// </summary>
    [Fact]
    public async Task GetStateChangesAsync_names_the_repeated_suspended_statuses_that_came_after_an_expiry()
    {
        var t = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
        (double Hours, bool Suspended, double Stored, bool Changes)[] history =
        [
            (0, true, 0, true), (1, true, 1, false), (2, true, 26, true), (3, true, 26.1, true), (4, false, 25.9, true),
            (5, true, 26.2, true), (6, true, 26.3, false), (31, true, 31, true), (32, true, 32, false),
        ];
        var ids = await SeedStoredAsync([.. history.Select(h => (t.AddHours(h.Hours), (bool?)h.Suspended, t.AddHours(h.Stored)))]);

        var changes = await _repository.GetStateChangesAsync(t, null, t.AddHours(100), TimeSpan.FromHours(24));
        var fromTheMiddle = await _repository.GetStateChangesAsync(t, t.AddHours(25.95), t.AddHours(26.05), TimeSpan.FromHours(24));

        changes.Should().BeEquivalentTo(ids.Where((_, i) => history[i].Changes));
        fromTheMiddle.Should().BeEquivalentTo([ids[2]]);
    }

    [Fact]
    public async Task GetStateChangesAsync_compares_each_snapshot_with_the_newest_before_it_that_says()
    {
        var t = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
        (int Hours, bool? Suspended, bool Changes)[] history =
        [
            (0, null, true), (1, false, false), (2, null, false), (3, false, false), (4, true, true), (5, null, true),
            (6, null, false), (7, true, true), (8, null, true), (31, null, false), (32, null, true), (33, null, false),
            (34, true, true), (35, false, true), (60, null, false), (61, false, false),
        ];
        var ids = await SeedStoredAsync([.. history.Select(h => (t.AddHours(h.Hours), h.Suspended, t.AddHours(h.Hours)))]);

        var changes = await _repository.GetStateChangesAsync(t, null, t.AddHours(100), TimeSpan.FromHours(24));
        var later = await _repository.GetStateChangesAsync(t.AddHours(20), t.AddHours(32), t.AddHours(34), TimeSpan.FromHours(24));

        changes.Should().BeEquivalentTo(ids.Where((_, i) => history[i].Changes));
        later.Should().BeEquivalentTo([ids[12]]);
    }

    [Fact]
    public async Task GetStateChangesAsync_names_a_snapshot_whose_prior_was_stored_after_it()
    {
        var t = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
        var ids = await SeedStoredAsync(
            (t, false, t), (t.AddHours(1), false, t.AddHours(9)), (t.AddHours(2), null, t.AddHours(2)),
            (t.AddHours(3), false, t.AddHours(3)), (t.AddHours(4), false, t.AddHours(4)));

        var changes = await _repository.GetStateChangesAsync(t, null, t.AddHours(100), TimeSpan.FromHours(24));

        changes.Should().BeEquivalentTo([ids[0], ids[2], ids[3]]);
    }

    /// <summary>
    /// A suspended snapshot stored after one dated later can follow a suspension that expired, whether that one is right
    /// after it, further on, or past the last snapshot asked about.
    /// </summary>
    [Fact]
    public async Task GetStateChangesAsync_names_a_suspended_snapshot_stored_after_one_dated_later()
    {
        var t = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
        DateTime At(int hours) => t.AddHours(hours);
        var ids = await SeedStoredAsync(
            (t, true, t), (At(1), true, At(1)), (At(2), true, At(30)), (At(3), true, At(31)), (At(4), true, At(4)),
            (At(5), true, At(32)), (At(29), null, At(29)));

        var changes = await _repository.GetStateChangesAsync(t, At(1), At(100), TimeSpan.FromHours(24));
        var latest = await _repository.GetStateChangesAsync(t, At(31), At(32), TimeSpan.FromHours(24));

        changes.Should().BeEquivalentTo([ids[2], ids[3], ids[4], ids[5], ids[6]]);
        latest.Should().BeEquivalentTo([ids[5]]);
    }

    /// <summary>Seeds snapshots dated and stored as given.</summary>
    private Task<List<Guid>> SeedStoredAsync(params (DateTime At, DateTime StoredAt)[] rows) =>
        SeedStoredAsync([.. rows.Select(row => (row.At, (bool?)null, row.StoredAt))]);

    /// <summary>Seeds snapshots dated, read as suspended or not, and stored as given.</summary>
    private async Task<List<Guid>> SeedStoredAsync(params (DateTime At, bool? Suspended, DateTime StoredAt)[] rows)
    {
        var ids = rows.Select(_ => Guid.CreateVersion7()).ToList();
        var entities = rows.Zip(ids, (row, id) => new PumpSnapshotEntity
        {
            Id = id,
            TenantId = TenantA,
            Timestamp = row.At,
            Suspended = row.Suspended,
            UtcOffset = 0,
        }).ToList();
        _context.PumpSnapshots.AddRange(entities);
        await _context.SaveChangesAsync();

        // The save stamps when a row was added, so the stored times are set on a second save.
        foreach (var (entity, (_, _, storedAt)) in entities.Zip(rows))
            entity.SysCreatedAt = storedAt;
        await _context.SaveChangesAsync();
        return ids;
    }

    [Fact]
    public async Task GetAsync_FiltersBySource()
    {
        // The list read advertises a source filter on GET /api/v4/device-status/pump; dropping the
        // predicate returned every connector's snapshots under a single connector's name.
        var t1 = new DateTime(2026, 4, 30, 10, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2026, 4, 30, 12, 0, 0, DateTimeKind.Utc);
        await SeedSourceAsync(TenantA,
            (t1, "carelink"),
            (t2, "nightscout"));

        var carelink = await _repository.GetAsync(null, null, device: null, source: "carelink");
        carelink.Should().ContainSingle().Which.Timestamp.Should().Be(t1);

        var unfiltered = await _repository.GetAsync(null, null, device: null, source: null);
        unfiltered.Should().HaveCount(2);
    }

    [Fact]
    public async Task GetLatestTimestampAsync_FiltersBySource()
    {
        // Regression: the device-status resume watermark is source-scoped — a 2nd connector's first
        // sync must not inherit a 1st connector's later timestamp (which would skip its backfill).
        var t1 = new DateTime(2026, 4, 30, 10, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2026, 4, 30, 12, 0, 0, DateTimeKind.Utc);
        await SeedSourceAsync(TenantA,
            (t1, "carelink"),
            (t2, "nightscout"));

        (await _repository.GetLatestTimestampAsync("carelink", DateTime.MaxValue)).Should().Be(t1);
        (await _repository.GetLatestTimestampAsync("nightscout", DateTime.MaxValue)).Should().Be(t2);
        (await _repository.GetLatestTimestampAsync("never-synced", DateTime.MaxValue)).Should().BeNull();
        (await _repository.GetLatestTimestampAsync(null, DateTime.MaxValue)).Should().Be(t2);
    }

    [Fact]
    public async Task GetLatestAsync_returns_null_when_no_rows()
    {
        var result = await _repository.GetLatestAsync(asOf: null, CancellationToken.None);

        result.Should().BeNull();
    }

    [Fact]
    public async Task GetLatestAsync_returns_latest_when_asOf_null()
    {
        var t1 = new DateTime(2026, 4, 30, 10, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2026, 4, 30, 12, 0, 0, DateTimeKind.Utc);
        await SeedAsync(TenantA, (t1, 80), (t2, 70));

        var result = await _repository.GetLatestAsync(asOf: null, CancellationToken.None);

        result.Should().NotBeNull();
        result!.Timestamp.Should().Be(t2);
        result.BatteryPercent.Should().Be(70);
    }

    [Fact]
    public async Task GetLatestAsync_filters_by_asOf_inclusive()
    {
        var t1 = new DateTime(2026, 4, 30, 10, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2026, 4, 30, 12, 0, 0, DateTimeKind.Utc);
        await SeedAsync(TenantA, (t1, 80), (t2, 70));

        // asOf == t2 (boundary): should include t2 (inclusive <=)
        var result = await _repository.GetLatestAsync(asOf: t2, CancellationToken.None);

        result!.Timestamp.Should().Be(t2);

        // asOf < t2: should return t1
        var earlier = await _repository.GetLatestAsync(
            asOf: new DateTime(2026, 4, 30, 11, 0, 0, DateTimeKind.Utc),
            CancellationToken.None);
        earlier!.Timestamp.Should().Be(t1);
    }

    [Fact]
    public async Task GetLatestAsync_respects_tenant_isolation()
    {
        var theirRow = new DateTime(2026, 4, 30, 23, 0, 0, DateTimeKind.Utc);
        await SeedAsync(TenantB, (theirRow, 5));

        var result = await _repository.GetLatestAsync(asOf: null, CancellationToken.None);

        result.Should().BeNull();
    }

    private static readonly DateTime Gap = new(2026, 4, 30, 12, 0, 0, DateTimeKind.Utc);
    private const string Pump = "CareLink BLE";

    [Theory]
    [InlineData(PumpLevel.Battery)]
    [InlineData(PumpLevel.Reservoir)]
    public async Task GetLastWithLevelAsync_reads_the_newest_level_of_the_same_pump(PumpLevel level)
    {
        var (device, other) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        Add("older", 60, 60);
        Add("newest", 40, 40);
        Add("a zero stored before", 20, 0);
        Add("no level", 15, null);
        Add("another serial", 10, 70, deviceId: other);
        Add("another uploader", 9, 71, name: "loop://phone");
        Add("later", -5, 72);
        Add("another tenant", 8, 73, tenant: TenantB);
        await _context.SaveChangesAsync();
        var gap = new PumpSnapshot { Timestamp = Gap, Device = Pump, DeviceId = device };

        var last = await _repository.GetLastWithLevelAsync(gap, level);

        last!.PumpStatus.Should().Be("newest");

        void Add(string note, int minutesBefore, int? value, Guid? deviceId = null, string name = Pump, Guid? tenant = null) =>
            _context.PumpSnapshots.Add(new PumpSnapshotEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant ?? TenantA,
                Timestamp = Gap.AddMinutes(-minutesBefore),
                Device = name,
                DeviceId = deviceId ?? device,
                BatteryPercent = value,
                Reservoir = value,
                PumpStatus = note,
            });
    }

    [Fact]
    public async Task GetLastWithLevelAsync_reads_a_typed_reservoir_but_no_level_older_than_its_reach()
    {
        var gap = new PumpSnapshot { Timestamp = Gap, Device = Pump };
        _context.PumpSnapshots.Add(Row(CareLinkLevels.LastLevelReach + TimeSpan.FromMinutes(1), Pump, null));
        await _context.SaveChangesAsync();
        (await _repository.GetLastWithLevelAsync(gap, PumpLevel.Reservoir)).Should().BeNull();
        (await _repository.GetLastWithLevelAsync(gap, PumpLevel.Battery)).Should().BeNull();

        _context.PumpSnapshots.Add(Row(TimeSpan.FromHours(1), null, DataSources.ManualEntry));
        await _context.SaveChangesAsync();

        (await _repository.GetLastWithLevelAsync(gap, PumpLevel.Reservoir))!.Timestamp.Should().Be(Gap.AddHours(-1));
        (await _repository.GetLastWithLevelAsync(gap, PumpLevel.Battery)).Should().BeNull("a person types in no battery");

        PumpSnapshotEntity Row(TimeSpan before, string? name, string? source) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantA,
            Timestamp = Gap - before,
            Device = name,
            DataSource = source,
            Reservoir = 90,
            BatteryPercent = 90,
        };
    }
}
