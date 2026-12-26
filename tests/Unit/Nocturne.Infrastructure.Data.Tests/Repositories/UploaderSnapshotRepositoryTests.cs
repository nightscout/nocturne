using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
public class UploaderSnapshotRepositoryTests : IDisposable
{
    private static readonly Guid TenantA = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid TenantB = Guid.Parse("00000000-0000-0000-0000-000000000002");

    private readonly NocturneDbContext _context;
    private readonly UploaderSnapshotRepository _repository;

    public UploaderSnapshotRepositoryTests()
    {
        _context = TestDbContextFactory.CreateInMemoryContext();
        _context.TenantId = TenantA;
        _repository = new UploaderSnapshotRepository(new TestNocturneDbContextFactory(_context), new SystemAuditContext(), NullLogger<UploaderSnapshotRepository>.Instance);
    }

    public void Dispose()
    {
        _context.Dispose();
        GC.SuppressFinalize(this);
    }

    private async Task SeedAsync(Guid tenantId, params (DateTime ts, int? battery, string? device)[] rows)
    {
        foreach (var (ts, battery, device) in rows)
        {
            _context.UploaderSnapshots.Add(new UploaderSnapshotEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                Timestamp = ts,
                UtcOffset = 0,
                Battery = battery,
                Device = device,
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
            _context.UploaderSnapshots.Add(new UploaderSnapshotEntity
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

    [Fact]
    public async Task GetAsync_FiltersBySource()
    {
        // The list read advertises a source filter on GET /api/v4/device-status/uploader; dropping the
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

    private static readonly DateTime At = new(2026, 4, 30, 12, 0, 0, DateTimeKind.Utc);

    private Task<int?> WeakestAsync() => _repository.GetWeakestBatteryAsync(At.AddMinutes(-30), At);

    [Fact]
    public async Task The_weakest_battery_is_the_lowest_of_the_newest_level_of_each_device()
    {
        await SeedAsync(TenantA,
            (At.AddMinutes(-20), 4, "phone"),
            (At.AddMinutes(-1), 90, "phone"),
            (At.AddMinutes(-25), 25, "tablet"),
            (At.AddMinutes(-29), 80, "tablet"));

        (await WeakestAsync()).Should().Be(25);
    }

    [Fact]
    public async Task A_charged_phone_reads_its_new_level()
    {
        await SeedAsync(TenantA, (At.AddMinutes(-5), 4, "phone"), (At, 90, "phone"));

        (await WeakestAsync()).Should().Be(90);
    }

    [Theory]
    [InlineData(-31, null)]
    [InlineData(-30, 4)]
    [InlineData(0, 4)]
    [InlineData(1, null)]
    public async Task A_level_outside_the_window_is_not_read(int minutes, int? expected)
    {
        await SeedAsync(TenantA, (At.AddMinutes(minutes), 4, "phone"));

        (await WeakestAsync()).Should().Be(expected);
    }

    [Fact]
    public async Task A_snapshot_with_no_level_does_not_hide_the_level_before_it()
    {
        await SeedAsync(TenantA, (At.AddMinutes(-5), 15, "phone"), (At, null, "phone"), (At, null, "tablet"));

        (await WeakestAsync()).Should().Be(15);
    }

    [Fact]
    public async Task Snapshots_that_name_no_device_are_one_device()
    {
        await SeedAsync(TenantA, (At.AddMinutes(-5), 4, null), (At.AddMinutes(-3), 6, ""), (At, 90, null));

        (await WeakestAsync()).Should().Be(90);
    }

    [Fact]
    public async Task Of_two_levels_at_one_instant_the_lower_counts()
    {
        await SeedAsync(TenantA, (At, 90, "phone"), (At, 15, "phone"));

        (await WeakestAsync()).Should().Be(15);
    }

    [Fact]
    public async Task The_weakest_battery_is_of_the_current_tenant()
    {
        await SeedAsync(TenantB, (At, 5, "phone"));
        await SeedAsync(TenantA, (At, 75, "tablet"));

        (await WeakestAsync()).Should().Be(75);
    }
}
