using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Mocks;
using Npgsql;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary><see cref="SitePlacementRepository"/> on PostgreSQL under the runtime role and Row Level Security.</summary>
[Trait("Category", "Integration")]
public class SitePlacementRepositoryTests(SitePlacementRepositoryTests.Database database)
    : IClassFixture<SitePlacementRepositoryTests.Database>
{
    public sealed class Database() : MigratedDatabase("site_placement_repo");

    private static readonly DateTime Now = new(2026, 12, 18, 7, 0, 0, DateTimeKind.Utc);

    private readonly RecordingRecordChanges _changes = new();

    private NocturneDbContext Context(Guid tenant) => TestContexts.Context(database.AppConnectionString, tenant, []);

    private SitePlacementRepository Repository(Guid tenant) =>
        new(new SuppliedContextFactory(() => Clocked(Context(tenant))), _changes);

    private static NocturneDbContext Clocked(NocturneDbContext db)
    {
        db.Clock = new FakeTimeProvider(new DateTimeOffset(Now));
        return db;
    }

    private async Task<Guid> TenantAsync()
    {
        var tenant = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(tenant, $"site-{tenant:N}", "site-placement-test");
        return tenant;
    }

    private async Task<Guid> DeviceEventAsync(Guid tenant)
    {
        await using var db = Context(tenant);
        var deviceEvent = new DeviceEventEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            EventType = nameof(DeviceEventType.SiteChange),
            Timestamp = Now.AddHours(-1),
        };
        db.DeviceEvents.Add(deviceEvent);
        await db.SaveChangesAsync();
        return deviceEvent.Id;
    }

    private async Task<Guid> PlacementAsync(Guid tenant, Guid? deviceEvent, DateTime? deletedAt = null, DateTime? placedAt = null,
        string zone = nameof(BodySite.BackLeftButtock), SitePlacementKind kind = SitePlacementKind.InfusionSite)
    {
        await using var db = Context(tenant);
        var placement = new SitePlacementEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            DeviceEventId = deviceEvent,
            Timestamp = placedAt ?? Now.AddHours(-1),
            DataSource = "aaps",
            Kind = kind.ToString(),
            BodySite = zone,
            DeletedAt = deletedAt,
        };
        db.SitePlacements.Add(placement);
        await db.SaveChangesAsync();
        return placement.Id;
    }

    private static SitePlacement New(Guid deviceEvent) => new()
    {
        DeviceEventId = deviceEvent,
        Timestamp = Now.AddHours(-1),
        DataSource = "aaps",
        Kind = SitePlacementKind.InfusionSite,
        BodySite = BodySite.FrontLeftLowerAbdomen,
        Arrow = SiteArrow.UpLeft,
    };

    private async Task<(List<SitePlacementEntity> Placements, List<DeviceEventEntity> Events)> StoredAsync(Guid tenant)
    {
        await using var db = Context(tenant);
        return (await db.SitePlacements.IgnoreQueryFilters().AsNoTracking().ToListAsync(),
            await db.DeviceEvents.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task Only_the_live_placements_of_the_events_asked_for_are_read()
    {
        var tenant = await TenantAsync();
        var asked = await DeviceEventAsync(tenant);
        var other = await DeviceEventAsync(tenant);
        var deleted = await DeviceEventAsync(tenant);
        var live = await PlacementAsync(tenant, asked);
        await PlacementAsync(tenant, other);
        await PlacementAsync(tenant, deleted, Now);
        await PlacementAsync(tenant, null, placedAt: Now.AddDays(-9));

        var read = await Repository(tenant).GetLiveByDeviceEventIdsAsync([asked, deleted]);

        read.Should().ContainSingle().Which.Should().Match<SitePlacement>(p => p.Id == live && p.DeviceEventId == asked);
        (await Repository(tenant).GetLiveByDeviceEventIdsAsync([])).Should().BeEmpty();
    }

    [Fact]
    public async Task A_row_in_a_zone_the_map_dropped_is_found_among_the_other_zones_and_rests_none()
    {
        var tenant = await TenantAsync();
        var dropped = await PlacementAsync(tenant, null, zone: "BackLeftCalf");
        var other = await PlacementAsync(tenant, null, placedAt: Now.AddHours(-2), zone: nameof(BodySite.Other));
        await PlacementAsync(tenant, null);
        var repository = Repository(tenant);

        var read = await repository.GetAsync(new(WithInjections: true, Zone: BodySite.Other), 10, 0, descending: true);

        read.Select(p => (p.Id, p.BodySite, p.RawBodySite)).Should().Equal(
            (dropped, BodySite.Other, "Back Left Calf"), (other, BodySite.Other, null));
        (await repository.GetZoneUsesAsync(Now, withInjections: true)).Where(u => u.Zone != BodySite.Other)
            .Should().ContainSingle().Which.Zone.Should().Be(BodySite.BackLeftButtock);
    }

    [Fact]
    public async Task Injections_are_read_counted_and_used_only_for_a_reader_who_may_read_them()
    {
        var tenant = await TenantAsync();
        await PlacementAsync(tenant, null);
        await PlacementAsync(tenant, null, zone: nameof(BodySite.BackRightButtock), kind: SitePlacementKind.Injection);
        var repository = Repository(tenant);

        foreach (var (with, expected) in new[] { (true, 2), (false, 1) })
        {
            (await repository.GetAsync(new(with), 10, 0, descending: true)).Should().HaveCount(expected);
            (await repository.CountAsync(new(with))).Should().Be(expected);
            (await repository.GetZoneUsesAsync(Now, with)).Should().HaveCount(expected);
        }
    }

    [Fact]
    public async Task A_write_adds_updates_and_removes_and_touches_each_event()
    {
        var tenant = await TenantAsync();
        var added = await DeviceEventAsync(tenant);
        var moved = await DeviceEventAsync(tenant);
        var removed = await DeviceEventAsync(tenant);
        var untouched = await DeviceEventAsync(tenant);
        var repository = Repository(tenant);
        await PlacementAsync(tenant, moved);
        await PlacementAsync(tenant, removed);
        var stored = (await repository.GetLiveByDeviceEventIdsAsync([moved, removed])).ToDictionary(p => p.DeviceEventId!.Value);
        (stored[moved].BodySite, stored[moved].DataSource) = (BodySite.SideRightUpperThigh, "another-uploader");
        var before = (await StoredAsync(tenant)).Events.Single(e => e.Id == untouched).SysUpdatedAt;

        await repository.WriteForDeviceEventsAsync([New(added), stored[moved]], [stored[removed]]);

        var (placements, events) = await StoredAsync(tenant);
        placements.Single(p => p.DeviceEventId == added).Should().Match<SitePlacementEntity>(p =>
            p.BodySite == nameof(BodySite.FrontLeftLowerAbdomen) && p.Arrow == nameof(SiteArrow.UpLeft) && p.DeletedAt == null);
        var movedRow = placements.Single(p => p.DeviceEventId == moved);
        (movedRow.BodySite, movedRow.DataSource)
            .Should().Be((nameof(BodySite.SideRightUpperThigh), "aaps"), "an edit keeps the source the placement was stored with");
        placements.Single(p => p.DeviceEventId == removed).DeletedAt.Should().Be(Now);
        events.Where(e => e.Id != untouched).Should().OnlyContain(e => e.SysUpdatedAt == Now);
        events.Single(e => e.Id == untouched).SysUpdatedAt.Should().Be(before);
        _changes.Changes.Should().ContainSingle().Which.RecordType.Should().Be(typeof(SitePlacement));
    }

    [Fact]
    public async Task A_write_of_only_a_new_placement_adds_it()
    {
        var tenant = await TenantAsync();
        var added = await DeviceEventAsync(tenant);

        await Repository(tenant).WriteForDeviceEventsAsync([New(added)], []);

        var (placements, events) = await StoredAsync(tenant);
        placements.Should().ContainSingle().Which.DeviceEventId.Should().Be(added);
        events.Single().SysUpdatedAt.Should().Be(Now);
    }

    [Fact]
    public async Task A_placement_is_listed_by_neither_discovery_nor_connections()
    {
        var tenant = await TenantAsync();
        await PlacementAsync(tenant, await DeviceEventAsync(tenant));
        var table = V4RecordTables.All.Single(t => t.Entity == typeof(SitePlacementEntity));

        await using var db = Context(tenant);
        (await table.BucketsAsync(db, Now.AddDays(-30), Now.AddDays(-1), CancellationToken.None)).Should().BeEmpty();
        (await table.WriterBucketsAsync(db, Now.AddDays(-30), Now.AddDays(-1), shownOnly: false, CancellationToken.None))
            .Should().BeEmpty();
    }

    [Fact]
    public async Task A_write_of_nothing_touches_nothing()
    {
        var tenant = await TenantAsync();
        await DeviceEventAsync(tenant);
        var before = (await StoredAsync(tenant)).Events.Single().SysUpdatedAt;

        await Repository(tenant).WriteForDeviceEventsAsync([], []);

        (await StoredAsync(tenant)).Events.Single().SysUpdatedAt.Should().Be(before);
        _changes.Changes.Should().BeEmpty();
    }
}
