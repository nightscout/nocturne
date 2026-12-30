using System.Data.Common;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Extensions;

/// <summary>
/// <see cref="SitePlacementSettlement"/> on PostgreSQL under the runtime role and Row Level Security: a placement
/// follows its source and its events through every way they are written.
/// </summary>
[Trait("Category", "Integration")]
public class SitePlacementSettlementTests(SitePlacementSettlementTests.Database database)
    : IClassFixture<SitePlacementSettlementTests.Database>
{
    public sealed class Database() : MigratedDatabase("site_settlement");

    private static readonly DateTime Day0 = DateTime.UtcNow.Date.AddDays(-30);

    private Guid _tenant;

    private NocturneDbContext Context(bool clamped = false)
    {
        var db = TestContexts.Context(database.AppConnectionString, _tenant, []);
        if (!clamped)
            return db;

        var reader = new CategoryReadContext();
        reader.ClampMemberHistory();
        return db.ReadingFrom(reader: reader);
    }

    private async Task StartAsync()
    {
        _tenant = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(_tenant, $"settle-{_tenant:N}", "site-settlement-test");
    }

    private async Task<Guid> EventAsync(DateTime at, DeviceEventType type = DeviceEventType.SiteChange, InlineSite? site = null, Guid? device = null)
    {
        await using var db = Context();
        var row = new DeviceEventEntity
        {
            Id = Guid.CreateVersion7(),
            EventType = type.ToString(),
            Timestamp = at,
            InlineSite = site,
            PatientDeviceId = device,
        };
        db.DeviceEvents.Add(row);
        await db.SaveChangesAsync();
        return row.Id;
    }

    private async Task<Guid> SiteAsync(DateTime at, SitePlacementKind kind = SitePlacementKind.InfusionSite, Guid? device = null)
    {
        await using var db = Context();
        var row = new SitePlacementEntity
        {
            Id = Guid.CreateVersion7(),
            Kind = kind.ToString(),
            Timestamp = at,
            PlacedAtSetByUser = true,
            EditedByUser = true,
            BodySite = nameof(BodySite.BackLeftButtock),
            PatientDeviceId = device,
        };
        db.SitePlacements.Add(row);
        await db.SaveChangesAsync();
        return row.Id;
    }

    private async Task<Guid> DeviceAsync(string? catalogId)
    {
        await using var db = Context();
        var row = new PatientDeviceEntity { Id = Guid.CreateVersion7(), DeviceCategory = nameof(DeviceCategory.CGM), CatalogId = catalogId };
        db.PatientDevices.Add(row);
        await db.SaveChangesAsync();
        return row.Id;
    }

    private async Task<List<SitePlacementEntity>> StoredAsync()
    {
        await using var db = Context();
        return await db.SitePlacements.IgnoreQueryFilters([NocturneDbContext.SoftDeleteFilterKey]).AsNoTracking()
            .OrderBy(p => p.Timestamp).ToListAsync();
    }

    private async Task<SitePlacementEntity> OfAsync(Guid source) =>
        (await StoredAsync()).Single(p => p.DeviceEventId == source || p.BolusId == source || p.BasalInjectionId == source);

    private async Task EditAsync<T>(Guid id, Action<T> change) where T : class, IIdentified
    {
        await using var db = Context();
        change(await db.Set<T>().IgnoreQueryFilters([NocturneDbContext.SoftDeleteFilterKey]).SingleAsync(e => e.Id == id));
        await db.SaveChangesAsync();
    }

    private static readonly InlineSite Belly = new(BodySite.FrontLeftLowerAbdomen, Orientation.Up);
    private static readonly InlineSite Thigh = new(BodySite.FrontRightUpperThigh, null);

    [Fact]
    public async Task An_event_with_a_site_stores_it_and_the_next_change_closes_it()
    {
        await StartAsync();
        var first = await EventAsync(Day0, site: Belly);
        var second = await EventAsync(Day0.AddDays(3), site: Thigh);

        var one = await OfAsync(first);
        (one.Kind, one.BodySite, one.Orientation, one.Timestamp, one.RemovedAt, one.ClosedByDeviceEventId).Should().Be(
            (nameof(SitePlacementKind.InfusionSite), nameof(BodySite.FrontLeftLowerAbdomen), nameof(Orientation.Up), Day0, Day0.AddDays(3), (Guid?)second));
        (await OfAsync(second)).RemovedAt.Should().BeNull();
    }

    [Fact]
    public async Task An_event_that_puts_nothing_in_stores_no_site()
    {
        await StartAsync();
        await EventAsync(Day0, DeviceEventType.SensorStop, Belly);
        (await StoredAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_change_imported_late_closes_the_site_before_it_and_not_after()
    {
        await StartAsync();
        var first = await EventAsync(Day0, site: Belly);
        await EventAsync(Day0.AddDays(6), site: Thigh);
        var late = await EventAsync(Day0.AddDays(3));

        (await OfAsync(first)).ClosedByDeviceEventId.Should().Be(late);
    }

    [Fact]
    public async Task A_site_recorded_after_its_events_ends_at_the_next_of_them()
    {
        await StartAsync();
        var second = await EventAsync(Day0.AddDays(5));
        await SiteAsync(Day0);

        (await StoredAsync()).Single().Should().Match<SitePlacementEntity>(p => p.RemovedAt == Day0.AddDays(5) && p.ClosedByDeviceEventId == second);
    }

    [Fact]
    public async Task A_closing_event_that_is_deleted_or_moved_moves_the_end()
    {
        await StartAsync();
        var first = await EventAsync(Day0, site: Belly);
        var closing = await EventAsync(Day0.AddDays(3));
        var after = await EventAsync(Day0.AddDays(6));

        await EditAsync<DeviceEventEntity>(closing, e => e.Timestamp = Day0.AddDays(4));
        (await OfAsync(first)).RemovedAt.Should().Be(Day0.AddDays(4));

        await EditAsync<DeviceEventEntity>(closing, e => e.DeletedAt = DateTime.UtcNow);
        (await OfAsync(first)).ClosedByDeviceEventId.Should().Be(after);

        await EditAsync<DeviceEventEntity>(closing, e => e.DeletedAt = null);
        (await OfAsync(first)).ClosedByDeviceEventId.Should().Be(closing);

        await EditAsync<DeviceEventEntity>(closing, e => e.EventType = nameof(DeviceEventType.ReservoirChange));
        (await OfAsync(first)).ClosedByDeviceEventId.Should().Be(after);
    }

    [Fact]
    public async Task A_bulk_delete_of_the_closing_event_opens_the_site_again()
    {
        await StartAsync();
        var first = await EventAsync(Day0, site: Belly);
        var closing = await EventAsync(Day0.AddDays(3));

        await using (var db = Context())
            await db.AuditedSoftDeleteAsync(db.DeviceEvents.Where(e => e.Id == closing), new SystemAuditContext(), "test");

        (await OfAsync(first)).RemovedAt.Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_site_is_deleted_and_restored_with_its_event(bool bulk)
    {
        await StartAsync();
        var id = await EventAsync(Day0, site: Belly);

        if (bulk)
        {
            await using var db = Context();
            await db.AuditedSoftDeleteAsync(db.DeviceEvents.Where(e => e.Id == id), new SystemAuditContext(), "test");
        }
        else
        {
            await EditAsync<DeviceEventEntity>(id, e => e.DeletedAt = DateTime.UtcNow);
        }

        (await OfAsync(id)).DeletedAt.Should().NotBeNull();

        await using (var db = Context())
            await db.RestoreDeletedGroupAsync<DeviceEventEntity>(id, "DeviceEvent");
        (await OfAsync(id)).DeletedAt.Should().BeNull();
    }

    [Fact]
    public async Task A_site_deleted_on_its_own_does_not_come_back_with_its_event()
    {
        await StartAsync();
        var id = await EventAsync(Day0, site: Belly);
        await EditAsync<SitePlacementEntity>((await OfAsync(id)).Id, p => p.DeletedAt = DateTime.UtcNow.AddMinutes(-1));

        await EditAsync<DeviceEventEntity>(id, e => e.DeletedAt = DateTime.UtcNow);
        await using (var db = Context())
            await db.RestoreDeletedGroupAsync<DeviceEventEntity>(id, "DeviceEvent");

        (await OfAsync(id)).DeletedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task An_erased_event_takes_its_site_with_it()
    {
        await StartAsync();
        var id = await EventAsync(Day0, site: Belly);
        await using (var db = Context())
            await db.DeviceEvents.Where(e => e.Id == id).ExecuteDeleteAsync();
        (await StoredAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_site_moves_in_time_with_its_event_unless_a_person_set_its_time()
    {
        await StartAsync();
        var id = await EventAsync(Day0, site: Belly);
        await EditAsync<DeviceEventEntity>(id, e => e.Timestamp = Day0.AddHours(2));
        (await OfAsync(id)).Timestamp.Should().Be(Day0.AddHours(2));

        await EditAsync<SitePlacementEntity>((await OfAsync(id)).Id, p => (p.Timestamp, p.PlacedAtSetByUser) = (Day0.AddHours(1), true));
        await EditAsync<DeviceEventEntity>(id, e => e.Timestamp = Day0.AddHours(3));
        (await OfAsync(id)).Timestamp.Should().Be(Day0.AddHours(1));
    }

    [Fact]
    public async Task An_injection_is_removed_when_it_is_placed_and_follows_its_bolus()
    {
        await StartAsync();
        Guid id = Guid.CreateVersion7();
        await using (var db = Context())
        {
            db.Boluses.Add(new BolusEntity { Id = id, Timestamp = Day0, Insulin = 4, InlineSite = Belly with { Orientation = null } });
            await db.SaveChangesAsync();
        }

        (await OfAsync(id)).Should().Match<SitePlacementEntity>(p => p.Kind == nameof(SitePlacementKind.Injection) && p.RemovedAt == Day0);

        await EditAsync<BolusEntity>(id, b => b.Timestamp = Day0.AddHours(1));
        (await OfAsync(id)).Should().Match<SitePlacementEntity>(p => p.Timestamp == Day0.AddHours(1) && p.RemovedAt == Day0.AddHours(1));

        await EditAsync<BolusEntity>(id, b => b.DeletedAt = DateTime.UtcNow);
        (await OfAsync(id)).DeletedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task A_change_takes_over_a_sensor_put_in_before_it_and_the_run_it_starts_is_linked()
    {
        await StartAsync();
        var cgm = await DeviceAsync("dexcom-g7");
        var old = await EventAsync(Day0, DeviceEventType.SensorChange, Thigh, cgm);
        var soaked = await SiteAsync(Day0.AddDays(9.5), SitePlacementKind.Sensor, cgm);
        var change = await EventAsync(Day0.AddDays(10), DeviceEventType.SensorChange, device: cgm);
        await EventAsync(Day0.AddDays(10).AddMinutes(30), DeviceEventType.SensorStart, device: cgm);
        var run = await RunAsync(TrackerCategory.Sensor, Day0.AddDays(10), change);

        var stored = await StoredAsync();
        stored.Single(p => p.DeviceEventId == old).RemovedAt.Should().Be(Day0.AddDays(10));
        var taken = stored.Single(p => p.Id == soaked);
        (taken.DeviceEventId, taken.RemovedAt, taken.TrackerInstanceId, taken.Timestamp).Should().Be((change, (DateTime?)null, run, Day0.AddDays(9.5)));
    }

    [Fact]
    public async Task An_earlier_change_imported_late_takes_the_site_from_the_later_one()
    {
        await StartAsync();
        var site = await SiteAsync(Day0);
        var later = await EventAsync(Day0.AddHours(40));
        var laterRun = await RunAsync(TrackerCategory.Cannula, Day0.AddHours(40), later);
        (await OfAsync(later)).TrackerInstanceId.Should().Be(laterRun);

        var before = await UpdatedAsync(later);
        var first = await EventAsync(Day0.AddHours(5));

        (await StoredAsync()).Should().ContainSingle().Which.Should().Match<SitePlacementEntity>(p =>
            p.Id == site && p.DeviceEventId == first && p.RemovedAt == Day0.AddHours(40) && p.ClosedByDeviceEventId == later && p.TrackerInstanceId == null);
        (await UpdatedAsync(later)).Should().BeAfter(before, "it no longer serves the site");
    }

    [Theory]
    [InlineData(-3)]
    [InlineData(1)]
    public async Task A_change_that_took_a_site_over_and_is_deleted_gives_it_back(double siteHours)
    {
        await StartAsync();
        var change = await EventAsync(Day0);
        var before = await UpdatedAsync(change);
        var site = await SiteAsync(Day0.AddHours(siteHours));
        (await OfAsync(change)).Id.Should().Be(site);
        (await UpdatedAsync(change)).Should().BeAfter(before, "it serves the site from now on");

        await EditAsync<DeviceEventEntity>(change, e => e.DeletedAt = DateTime.UtcNow);
        (await StoredAsync()).Should().ContainSingle().Which.Should().Match<SitePlacementEntity>(p =>
            p.DeviceEventId == null && !p.TakenOver && p.DeletedAt == null && p.RemovedAt == null);

        await EditAsync<DeviceEventEntity>(change, e => e.DeletedAt = null);
        (await OfAsync(change)).Id.Should().Be(site);
    }

    [Fact]
    public async Task Two_sites_go_to_two_changes_when_a_change_between_them_comes_late()
    {
        await StartAsync();
        var pump = await DeviceAsync("dexcom-g7");
        var one = await SiteAsync(Day0, device: pump);
        var two = await SiteAsync(Day0.AddHours(30), device: pump);
        var last = await EventAsync(Day0.AddHours(40), device: pump);
        (await OfAsync(last)).Id.Should().Be(two);
        var first = await EventAsync(Day0.AddHours(10), device: pump);

        (await OfAsync(first)).Should().Match<SitePlacementEntity>(p => p.Id == one && p.RemovedAt == Day0.AddHours(40));
        (await OfAsync(last)).Should().Match<SitePlacementEntity>(p => p.Id == two && p.RemovedAt == null);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_old_site_that_one_record_of_a_change_took_over_gives_way_to_the_site_of_the_other(bool takerIsPrimary)
    {
        await StartAsync();
        var old = await SiteAsync(Day0);
        var taker = await EventAsync(Day0.AddHours(40));
        (await OfAsync(taker)).Id.Should().Be(old);
        var other = await EventAsync(Day0.AddHours(40).AddMinutes(1), site: Thigh);
        var primary = takerIsPrimary ? taker : other;
        await LinkAsync(taker, other, primaryId: takerIsPrimary ? other : taker);

        await PrimaryAsync(primary, takerIsPrimary ? other : taker);

        (await OfAsync(primary)).Should().Match<SitePlacementEntity>(p =>
            p.BodySite == nameof(BodySite.FrontRightUpperThigh) && p.RemovedAt == null && p.DeletedAt == null);
        (await StoredAsync()).Single(p => p.Id == old).Should().Match<SitePlacementEntity>(p =>
            p.DeviceEventId == null && p.DeletedAt == null && p.RemovedAt != null);
    }

    [Fact]
    public async Task A_site_taken_over_goes_to_the_record_that_stands_for_its_change()
    {
        await StartAsync();
        var site = await SiteAsync(Day0);
        var copy = await EventAsync(Day0.AddHours(40));
        var primary = await EventAsync(Day0.AddHours(40).AddMinutes(1));
        await LinkAsync(copy, primary, primaryId: copy);
        await PrimaryAsync(primary, copy);

        (await OfAsync(primary)).Should().Match<SitePlacementEntity>(p => p.Id == site && p.TakenOver && p.RemovedAt == null);
    }

    [Fact]
    public async Task A_site_taken_over_keeps_the_kind_and_device_a_person_gave_it()
    {
        await StartAsync();
        var (own, other) = (await DeviceAsync("dexcom-g7"), await DeviceAsync("dexcom-g7"));
        var site = await SiteAsync(Day0, device: own);
        var change = await EventAsync(Day0.AddHours(4));
        (await OfAsync(change)).Id.Should().Be(site);

        await EditAsync<DeviceEventEntity>(change, e => e.EventType = nameof(DeviceEventType.CannulaChange));
        (await OfAsync(change)).PatientDeviceId.Should().Be(own);
        await EditAsync<DeviceEventEntity>(change, e => (e.EventType, e.PatientDeviceId) = (nameof(DeviceEventType.SensorChange), other));

        (await StoredAsync()).Should().ContainSingle().Which.Should().Match<SitePlacementEntity>(p =>
            p.DeviceEventId == null && p.Kind == nameof(SitePlacementKind.InfusionSite) && p.PatientDeviceId == own && p.RemovedAt == null);
    }

    [Fact]
    public async Task A_site_recorded_after_its_run_was_ended_by_hand_ends_with_the_run()
    {
        await StartAsync();
        var change = await EventAsync(Day0);
        var run = await RunAsync(TrackerCategory.Cannula, Day0, change);
        await new Nocturne.Infrastructure.Data.Repositories.TrackerRepository(new SuppliedContextFactory(() => Context()), TimeProvider.System)
            .CompleteInstanceAsync(run, CompletionReason.Completed, completedAt: Day0.AddDays(2));

        await SiteAsync(Day0.AddHours(1));

        (await OfAsync(change)).Should().Match<SitePlacementEntity>(p => p.TrackerInstanceId == run && p.RemovedAt == Day0.AddDays(2));
    }

    [Fact]
    public async Task Two_sites_each_move_to_an_earlier_change_in_one_save()
    {
        await StartAsync();
        var pump = await DeviceAsync("dexcom-g7");
        var one = await SiteAsync(Day0.AddHours(19), device: pump);
        var middle = await EventAsync(Day0.AddHours(20), device: pump);
        var two = await SiteAsync(Day0.AddHours(21.5), device: pump);
        var last = await EventAsync(Day0.AddHours(40), device: pump);
        ((await OfAsync(middle)).Id, (await OfAsync(last)).Id).Should().Be((one, two));

        var first = await EventAsync(Day0.AddHours(17), device: pump);

        ((await OfAsync(first)).Id, (await OfAsync(middle)).Id).Should().Be((one, two));
        (await StoredAsync()).Select(p => p.RemovedAt).Should().Equal(Day0.AddHours(20), Day0.AddHours(40));
    }

    [Fact]
    public async Task A_run_that_a_person_ended_before_it_started_does_not_end_the_site_of_its_change()
    {
        await StartAsync();
        var change = await EventAsync(Day0.AddHours(40));
        var run = await RunAsync(TrackerCategory.Cannula, Day0.AddHours(40), change);
        await new Nocturne.Infrastructure.Data.Repositories.TrackerRepository(new SuppliedContextFactory(() => Context()), TimeProvider.System)
            .CompleteInstanceAsync(run, CompletionReason.Completed, completedAt: Day0.AddHours(20));

        var site = await SiteAsync(Day0.AddHours(5));
        await SiteAsync(Day0.AddDays(5));

        (await OfAsync(change)).Should().Match<SitePlacementEntity>(p => p.Id == site && p.TrackerInstanceId == run && p.RemovedAt == null);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_settlement_that_deadlocks_runs_again_and_stores_the_site(bool outerTransaction)
    {
        await StartAsync();
        var deadlock = new DeadlockOnce();
        await using var db = TestContexts.Context(database.AppConnectionString, _tenant, [deadlock], o => o.EnableRetryOnFailure());
        var row = new DeviceEventEntity
        {
            Id = Guid.CreateVersion7(),
            EventType = nameof(DeviceEventType.SiteChange),
            Timestamp = Day0,
            InlineSite = Belly,
        };
        db.DeviceEvents.Add(row);

        if (outerTransaction)
            await db.ExecuteInTransactionAsync(token => db.SaveChangesAsync(token));
        else
            await db.SaveChangesAsync();

        deadlock.Threw.Should().BeTrue();
        (await OfAsync(row.Id)).BodySite.Should().Be(nameof(BodySite.FrontLeftLowerAbdomen));
    }

    /// <summary>Fails the first insert of a placement as PostgreSQL ends one of two transactions that wait for each other.</summary>
    private sealed class DeadlockOnce : DbCommandInterceptor
    {
        public bool Threw { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Threw || !command.CommandText.Contains("INSERT INTO site_placements", StringComparison.Ordinal))
                return ValueTask.FromResult(result);

            Threw = true;
            throw new PostgresException("deadlock detected", "ERROR", "ERROR", PostgresErrorCodes.DeadlockDetected);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_run_that_is_deleted_leaves_the_end_a_person_gave_its_site(bool withDefinition)
    {
        await StartAsync();
        var id = await EventAsync(Day0, site: Belly);
        var run = await RunAsync(TrackerCategory.Cannula, Day0, id);
        var repository = new Nocturne.Infrastructure.Data.Repositories.TrackerRepository(new SuppliedContextFactory(() => Context()), TimeProvider.System);
        await repository.CompleteInstanceAsync(run, CompletionReason.Completed, completedAt: Day0.AddDays(2));
        Guid definition;
        await using (var db = Context())
            definition = (await db.TrackerInstances.SingleAsync(r => r.Id == run)).DefinitionId;

        (withDefinition ? await repository.DeleteDefinitionAsync(definition) : await repository.DeleteInstanceAsync(run)).Should().BeTrue();
        await EditAsync<SitePlacementEntity>((await OfAsync(id)).Id, p => p.Notes = "sore");

        (await OfAsync(id)).Should().Match<SitePlacementEntity>(p => p.TrackerInstanceId == null && p.RemovedAt == Day0.AddDays(2));
    }

    private async Task<DateTime> UpdatedAsync(Guid deviceEvent)
    {
        await using var db = Context();
        return (await db.DeviceEvents.AsNoTracking().SingleAsync(e => e.Id == deviceEvent)).SysUpdatedAt;
    }

    [Fact]
    public async Task A_start_past_the_life_in_the_catalog_closes_the_sensor()
    {
        await StartAsync();
        var cgm = await DeviceAsync("dexcom-g7");
        var id = await EventAsync(Day0, DeviceEventType.SensorStart, Thigh, cgm);
        await EventAsync(Day0.AddHours(250), DeviceEventType.SensorStart, device: cgm);
        (await OfAsync(id)).RemovedAt.Should().BeNull("ten days and twelve hours is the life with the grace period");
        await EventAsync(Day0.AddHours(254), DeviceEventType.SensorStart, device: cgm);
        (await OfAsync(id)).RemovedAt.Should().Be(Day0.AddHours(254));
    }

    /// <summary>A sensor of an unknown model has no known life, so no start ends it until the person picks the model.</summary>
    [Fact]
    public async Task A_model_picked_later_ends_the_open_sensor_at_the_start_that_was_past_its_life()
    {
        await StartAsync();
        var cgm = await DeviceAsync(null);
        var other = await DeviceAsync(null);
        var id = await EventAsync(Day0, DeviceEventType.SensorStart, Thigh, cgm);
        await EventAsync(Day0.AddDays(11), DeviceEventType.SensorStart, device: cgm);
        await EventAsync(Day0.AddDays(22), DeviceEventType.SensorStart, device: cgm);
        (await OfAsync(id)).RemovedAt.Should().BeNull();

        await EditAsync<PatientDeviceEntity>(other, d => d.CatalogId = "dexcom-g7");
        await EditAsync<PatientDeviceEntity>(cgm, d => d.Notes = "left arm");
        (await OfAsync(id)).RemovedAt.Should().BeNull();
        await EditAsync<PatientDeviceEntity>(cgm, d => d.CatalogId = "dexcom-g7");

        (await OfAsync(id)).RemovedAt.Should().Be(Day0.AddDays(11));
    }

    /// <summary>A person adds the site with no device. The starts that end it name theirs.</summary>
    [Fact]
    public async Task A_model_picked_later_ends_an_open_sensor_that_names_no_device()
    {
        await StartAsync();
        var cgm = await DeviceAsync(null);
        var id = await SiteAsync(Day0, SitePlacementKind.Sensor);
        await EventAsync(Day0.AddDays(11), DeviceEventType.SensorStart, device: cgm);
        await EventAsync(Day0.AddDays(22), DeviceEventType.SensorStart, device: cgm);
        (await StoredAsync()).Single(p => p.Id == id).RemovedAt.Should().BeNull();

        await EditAsync<PatientDeviceEntity>(cgm, d => d.CatalogId = "dexcom-g7");

        (await StoredAsync()).Single(p => p.Id == id).RemovedAt.Should().Be(Day0.AddDays(11));
    }

    /// <summary>The start at 11 days was past the life of the model the device was then, and is within that of the new one.</summary>
    [Fact]
    public async Task A_device_changed_to_a_model_with_a_longer_life_keeps_the_ends_its_starts_gave()
    {
        await StartAsync();
        var cgm = await DeviceAsync("dexcom-g6");
        var ended = await EventAsync(Day0, DeviceEventType.SensorStart, Thigh, cgm);
        var open = await EventAsync(Day0.AddDays(11), DeviceEventType.SensorStart, Belly, cgm);
        (await OfAsync(ended)).RemovedAt.Should().Be(Day0.AddDays(11));

        await EditAsync<PatientDeviceEntity>(cgm, d => d.CatalogId = "dexcom-g7-15-day");

        (await OfAsync(ended)).RemovedAt.Should().Be(Day0.AddDays(11));
        (await OfAsync(open)).RemovedAt.Should().BeNull();
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("event", false)]
    public async Task A_run_ended_by_hand_ends_its_site_and_one_an_event_ended_does_not(string? endedBy, bool ends)
    {
        await StartAsync();
        var id = await EventAsync(Day0, site: Belly);
        var run = await RunAsync(TrackerCategory.Cannula, Day0, id);
        await using (var db = Context())
        {
            var repository = new Nocturne.Infrastructure.Data.Repositories.TrackerRepository(
                new SuppliedContextFactory(() => Context()), TimeProvider.System);
            await repository.CompleteInstanceAsync(
                run, CompletionReason.Completed, completeTreatmentId: endedBy is null ? null : Guid.NewGuid().ToString(), completedAt: Day0.AddDays(2));
        }

        (await OfAsync(id)).RemovedAt.Should().Be(ends ? Day0.AddDays(2) : null);
    }

    [Fact]
    public async Task A_copy_gives_its_site_to_the_record_that_stands_for_it_and_gets_it_back()
    {
        await StartAsync();
        var copy = await EventAsync(Day0, site: Belly);
        var primary = await EventAsync(Day0.AddMinutes(1));
        await LinkAsync(copy, primary, primaryId: copy);

        await PrimaryAsync(primary, copy);
        (await StoredAsync()).Should().ContainSingle().Which.Should().Match<SitePlacementEntity>(p =>
            p.DeviceEventId == primary && p.DeletedAt == null && p.Timestamp == Day0.AddMinutes(1) && p.RemovedAt == null);

        await PrimaryAsync(copy, primary);
        (await StoredAsync()).Should().ContainSingle().Which.Should().Match<SitePlacementEntity>(p =>
            p.DeviceEventId == copy && p.RemovedAt == null);
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    public async Task Of_two_sites_of_one_change_the_edited_one_stays_else_that_of_the_primary(
        bool copyEdited, bool primaryEdited, bool primaryStays)
    {
        await StartAsync();
        var copy = await EventAsync(Day0, site: Belly);
        var primary = await EventAsync(Day0.AddMinutes(1), DeviceEventType.CannulaChange, Thigh);
        await EditAsync<SitePlacementEntity>((await OfAsync(copy)).Id, p => p.EditedByUser = copyEdited);
        await EditAsync<SitePlacementEntity>((await OfAsync(primary)).Id, p => p.EditedByUser = primaryEdited);
        await LinkAsync(copy, primary, primaryId: copy);

        await PrimaryAsync(primary, copy);

        var live = (await StoredAsync()).Where(p => p.DeletedAt is null).Should().ContainSingle().Subject;
        (live.DeviceEventId, live.BodySite).Should().Be(
            (primary, primaryStays ? nameof(BodySite.FrontRightUpperThigh) : nameof(BodySite.FrontLeftLowerAbdomen)));
    }

    [Fact]
    public async Task Deleting_the_primary_of_a_group_for_its_source_gives_its_site_to_the_survivor()
    {
        await StartAsync();
        var primary = await EventAsync(Day0, site: Belly);
        var survivor = await EventAsync(Day0.AddMinutes(1));
        await LinkAsync(primary, survivor, primaryId: primary);

        await using (var db = Context())
            await db.AuditedSoftDeleteAsync(db.DeviceEvents.Where(e => e.Id == primary), new SystemAuditContext(), "test");

        (await StoredAsync()).Should().ContainSingle().Which.Should().Match<SitePlacementEntity>(p => p.DeviceEventId == survivor && p.DeletedAt == null);
    }

    [Fact]
    public async Task A_clamped_writer_closes_a_sensor_older_than_their_window()
    {
        await StartAsync();
        var id = await EventAsync(Day0, site: Belly);
        var at = NocturneDbContext.AtStoredPrecision(DateTime.UtcNow.AddMinutes(-5));
        await using (var db = Context(clamped: true))
        {
            db.DeviceEvents.Add(new DeviceEventEntity { Id = Guid.CreateVersion7(), EventType = nameof(DeviceEventType.PodChange), Timestamp = at });
            await db.SaveChangesAsync();
        }

        (await OfAsync(id)).RemovedAt.Should().BeCloseTo(at, TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public async Task Another_tenants_events_change_nothing()
    {
        await StartAsync();
        var id = await EventAsync(Day0, site: Belly);
        var tenant = _tenant;
        await StartAsync();
        await EventAsync(Day0.AddDays(3));
        _tenant = tenant;
        (await OfAsync(id)).RemovedAt.Should().BeNull();
    }

    [Fact]
    public async Task Two_changes_saved_at_once_leave_the_end_of_the_earlier_one()
    {
        await StartAsync();
        var id = await EventAsync(Day0, site: Belly);
        for (var i = 0; i < 5; i++)
            await Task.WhenAll(EventAsync(Day0.AddDays(20 - 2 * i)), EventAsync(Day0.AddDays(19 - 2 * i)));
        (await OfAsync(id)).RemovedAt.Should().Be(Day0.AddDays(11));
    }

    [Fact]
    public async Task The_pass_over_stored_sites_ends_each_at_the_next_change_and_a_second_changes_nothing()
    {
        await StartAsync();
        List<Guid> events = [];
        foreach (var day in new[] { 0, 2.5, 5 })
            events.Add(await EventAsync(Day0.AddDays(day), site: Belly));
        var deleted = await EventAsync(Day0.AddDays(7), site: Thigh);
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync(
                $"""
                SELECT set_config('app.current_tenant_id', '{_tenant}', false);
                UPDATE site_placements SET removed_at = NULL, closed_by_device_event_id = NULL;
                UPDATE device_events SET deleted_at = now() WHERE id = '{deleted}';
                INSERT INTO site_placements (id, tenant_id, kind, body_site, placed_at, placed_at_set_by_user, removed_at_set_by_user)
                VALUES (gen_random_uuid(), '{_tenant}', 'Sensor', 'BackLeftButtock', now(), false, false);
                """);
        }

        var repository = new SitePlacementRepository(new SuppliedContextFactory(() => Context()));
        (await repository.SettleAllAsync()).Should().BePositive();

        var stored = await StoredAsync();
        stored.Should().HaveCount(4, "the site an erased event left behind is erased");
        events.Select(e => stored.Single(p => p.DeviceEventId == e).RemovedAt)
            .Should().Equal(Day0.AddDays(2.5), Day0.AddDays(5), null);
        stored.Single(p => p.DeviceEventId == deleted).DeletedAt.Should().NotBeNull();
        (await repository.SettleAllAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_running_sensor_needs_a_site_until_one_of_its_own_device_is_worn()
    {
        await StartAsync();
        var (cgm, other) = (await DeviceAsync("dexcom-g7"), await DeviceAsync("dexcom-g7"));
        var change = await EventAsync(Day0, DeviceEventType.SensorChange, device: cgm);
        var run = await RunAsync(TrackerCategory.Sensor, Day0, change);
        await SiteAsync(Day0.AddDays(-5), SitePlacementKind.Sensor, other);
        var repository = new SitePlacementRepository(new SuppliedContextFactory(() => Context()));
        (await repository.GetRunsWithoutSiteAsync()).Should().Equal(new RunWithoutSite(run, SitePlacementKind.Sensor));

        await SiteAsync(Day0.AddDays(1), SitePlacementKind.Sensor, cgm);
        (await repository.GetRunsWithoutSiteAsync()).Should().BeEmpty();
    }

    private async Task<Guid> RunAsync(TrackerCategory category, DateTime at, Guid startedBy)
    {
        await using var db = Context();
        var definition = new TrackerDefinitionEntity { Id = Guid.CreateVersion7(), Name = "run", Category = category, CreatedBy = "test" };
        var run = new TrackerInstanceEntity
        {
            Id = Guid.CreateVersion7(),
            DefinitionId = definition.Id,
            StartedAt = at,
            StartTreatmentId = startedBy.ToString(),
            CreatedBy = "test",
        };
        db.TrackerDefinitions.Add(definition);
        db.TrackerInstances.Add(run);
        await db.SaveChangesAsync();
        return run.Id;
    }

    private async Task LinkAsync(Guid one, Guid other, Guid primaryId)
    {
        await using var db = Context();
        var canonical = Guid.CreateVersion7();
        foreach (var id in new[] { one, other })
        {
            db.LinkedRecords.Add(new LinkedRecordEntity
            {
                Id = Guid.CreateVersion7(),
                CanonicalId = canonical,
                RecordId = id,
                RecordType = RecordTypeKeys.Key(RecordType.DeviceEvent),
                IsPrimary = id == primaryId,
                DataSource = id.ToString("N")[..8],
                SourceTimestamp = Day0.ToMills(),
            });
        }

        await db.SaveChangesAsync();
        await db.DeviceEvents.Where(e => (e.Id == one || e.Id == other) && e.Id != primaryId)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.IsDuplicate, true));
    }

    private async Task PrimaryAsync(Guid primary, Guid copy)
    {
        await using var db = Context();
        await db.ExecuteInTransactionAsync(token => DuplicateGroupPrimaries.SetPrimariesAsync(
            db, RecordType.DeviceEvent, [new PrimaryChange(primary, true), new PrimaryChange(copy, false)], token));
    }
}
