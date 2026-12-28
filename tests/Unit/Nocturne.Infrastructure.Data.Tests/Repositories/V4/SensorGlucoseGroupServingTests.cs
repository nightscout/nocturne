using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Services.Deduplication;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>
/// A duplicate group of readings whose relay copy arrived before the device's own reading, which
/// leads it: v1 serves the group as the device's reading, filled from the relay's copy, under the
/// relay copy's id, which is the id its clients already hold.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
[Trait("Category", "SensorGlucose")]
public class SensorGlucoseGroupServingTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000005");
    private static readonly DateTime At = new(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc);
    private const string RelayLegacyId = "507f1f77bcf86cd799439011";

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly Exposed _repo;

    private sealed class Exposed(INocturneDbContextFactory contexts)
        : SensorGlucoseRepository(contexts, Mock.Of<IDuplicateLinker>(), new TestAuditActor(), NullLogger<SensorGlucoseRepository>.Instance, TimeProvider.System)
    {
        public Task<IReadOnlyList<SensorGlucose>> Gate(IReadOnlyList<SensorGlucose> readings) =>
            FilterLegacyProjectionAsync(readings, CancellationToken.None);
    }

    public SensorGlucoseGroupServingTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
        _context = _db.CreateContext();
        _repo = new Exposed(new TestNocturneDbContextFactory(_context));
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task A_by_id_read_of_the_devices_reading_is_served_as_the_group()
    {
        var (_, device) = await SeedGroupAsync();

        var served = await _repo.GetServedForEntriesAsync((await _repo.GetByIdAsync(device.Id))!);

        served!.LegacyId.Should().Be(RelayLegacyId);
        served.Mgdl.Should().Be(121);
        served.Direction.Should().Be(GlucoseDirection.Flat, "the device's reading lacks it and the relay's copy has it");
    }

    /// <summary>An edit is written onto the reading it read, under that reading's own id.</summary>
    [Fact]
    public async Task A_by_id_read_leaves_the_reading_it_was_given_as_it_is_stored()
    {
        var (_, device) = await SeedGroupAsync();
        var read = (await _repo.GetByIdAsync(device.Id))!;
        var legacyId = read.LegacyId;

        await _repo.GetServedForEntriesAsync(read);

        read.LegacyId.Should().Be(legacyId).And.NotBe(RelayLegacyId);
        read.Direction.Should().BeNull();
    }

    [Fact]
    public async Task A_reading_in_no_group_is_served_as_itself()
    {
        var alone = new SensorGlucoseEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            Timestamp = At,
            Mgdl = 99,
            DataSource = DataSources.DexcomConnector,
        };
        _context.SensorGlucose.Add(alone);
        await _context.SaveChangesAsync();

        (await _repo.GetServedForEntriesAsync((await _repo.GetByIdAsync(alone.Id))!)).Should().BeNull();
    }

    [Fact]
    public async Task The_live_broadcast_sends_the_group_and_leaves_the_writes_own_reading_unchanged()
    {
        var (_, device) = await SeedGroupAsync();
        var written = (await _repo.GetByIdAsync(device.Id))!;
        var legacyId = written.LegacyId;

        var sent = await _repo.Gate([written]);

        sent.Should().ContainSingle().Which.LegacyId.Should().Be(RelayLegacyId);
        sent[0].Direction.Should().Be(GlucoseDirection.Flat);
        written.LegacyId.Should().Be(legacyId);
        written.Direction.Should().BeNull();
    }

    [Fact]
    public async Task A_group_is_sent_once_when_a_drifted_flag_shows_both_of_its_copies()
    {
        var (relay, device) = await SeedGroupAsync();
        relay.IsDuplicate = false;
        await _context.SaveChangesAsync();

        var sent = await _repo.Gate([(await _repo.GetByIdAsync(relay.Id))!, (await _repo.GetByIdAsync(device.Id))!]);

        sent.Should().ContainSingle().Which.Mgdl.Should().Be(121);
        sent[0].LegacyId.Should().Be(RelayLegacyId);
    }

    [Fact]
    public async Task A_primary_that_is_also_the_groups_identity_is_served_filled_under_its_own_id()
    {
        var device = Reading(DataSources.DexcomConnector, 121, direction: null, "device-reading");
        var relay = Reading(DataSources.GlookoConnector, 118, "Flat", RelayLegacyId, isDuplicate: true);
        await LinkAsync(primary: device, copy: relay, copyArrivedLater: true);
        var read = (await _repo.GetByIdAsync(device.Id))!;

        var served = await _repo.GetServedForEntriesAsync(read);

        served!.Direction.Should().Be(GlucoseDirection.Flat);
        served.LegacyId.Should().Be("device-reading");
    }

    [Fact]
    public async Task Only_the_groups_identity_reaches_its_primary()
    {
        var (relay, device) = await SeedGroupAsync();

        (await _repo.GetServedPrimaryIdAsync(relay.Id)).Should().Be(device.Id);
        (await _repo.GetServedPrimaryIdAsync(device.Id)).Should().BeNull("the primary is reached as itself");
        (await _repo.GetServedPrimaryIdAsync(Guid.CreateVersion7())).Should().BeNull();
    }

    /// <summary>The relay's copy, then the device's own reading a second later, which leads the group.</summary>
    [Fact]
    public async Task The_copy_a_source_holds_in_a_group_is_named_by_its_legacy_id_while_it_is_live()
    {
        var relay = Reading(DataSources.NightscoutConnector.ToUpperInvariant(), 118, "Flat", RelayLegacyId, isDuplicate: true);
        var device = Reading(DataSources.DexcomConnector, 121, direction: null, "device-reading");
        await LinkAsync(primary: device, copy: relay, copyArrivedLater: false);

        (await DuplicateGroupServing.CopyLegacyIdAsync(_context, device.Id, DataSources.NightscoutConnector, default))
            .Should().Be(RelayLegacyId);
        (await DuplicateGroupServing.CopyLegacyIdAsync(_context, relay.Id, DataSources.NightscoutConnector, default))
            .Should().BeNull("a record is not its own copy");
        (await DuplicateGroupServing.CopyLegacyIdAsync(_context, device.Id, DataSources.GlookoConnector, default))
            .Should().BeNull();

        relay.DeletedAt = At;
        await _context.SaveChangesAsync();
        (await DuplicateGroupServing.CopyLegacyIdAsync(_context, device.Id, DataSources.NightscoutConnector, default))
            .Should().BeNull("a deleted copy is no longer held upstream for the group");
    }

    /// <summary>One id can lead a group of each type it was stored as; the copy can be in any of them.</summary>
    [Fact]
    public async Task The_copy_a_source_holds_is_found_in_a_group_of_another_type_the_record_leads()
    {
        var device = Reading(DataSources.DexcomConnector, 121, direction: null, "device-reading");
        var glooko = Reading(DataSources.GlookoConnector, 120, direction: null, "glooko-reading", isDuplicate: true);
        await LinkAsync(primary: device, copy: glooko, copyArrivedLater: true);
        var relayed = DeviceEvent(DataSources.NightscoutConnector, "relayed-event");
        var canonical = Guid.CreateVersion7();
        _context.LinkedRecords.AddRange(
            Link(canonical, device.Id, isPrimary: true, device.DataSource!, RecordType.DeviceEvent),
            Link(canonical, relayed.Id, isPrimary: false, relayed.DataSource!, RecordType.DeviceEvent));
        await _context.SaveChangesAsync();

        (await DuplicateGroupServing.CopyLegacyIdAsync(_context, device.Id, DataSources.NightscoutConnector, default))
            .Should().Be("relayed-event");
    }

    /// <summary>A group is its id and its type: a link of another type under the same id is in no group of the record's.</summary>
    [Fact]
    public async Task A_link_of_another_type_under_the_records_group_id_is_not_its_copy()
    {
        var device = Reading(DataSources.DexcomConnector, 121, direction: null, "device-reading");
        var glooko = Reading(DataSources.GlookoConnector, 120, direction: null, "glooko-reading", isDuplicate: true);
        await LinkAsync(primary: device, copy: glooko, copyArrivedLater: true);
        var relayed = DeviceEvent(DataSources.NightscoutConnector, "relayed-event");
        var glucoseGroup = await _context.LinkedRecords.Where(l => l.RecordId == device.Id).Select(l => l.CanonicalId).SingleAsync();
        _context.LinkedRecords.Add(Link(glucoseGroup, relayed.Id, isPrimary: false, relayed.DataSource!, RecordType.DeviceEvent));
        await _context.SaveChangesAsync();

        (await DuplicateGroupServing.CopyLegacyIdAsync(_context, device.Id, DataSources.NightscoutConnector, default))
            .Should().BeNull();
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Deleting_a_copy_stamps_the_primary_it_leaves_in_place_when_the_group_takes_another_id(
        bool copyArrivedLater, bool stamped)
    {
        var relay = Reading(DataSources.GlookoConnector, 118, "Flat", RelayLegacyId, isDuplicate: true);
        var device = Reading(DataSources.DexcomConnector, 121, direction: null, "device-reading");
        await LinkAsync(primary: device, copy: relay, copyArrivedLater);
        relay.DeletedAt = At;
        await _context.SaveChangesAsync();

        var repoint = await DuplicateGroupPrimaries.RepointAwayFromAsync(_context, RecordType.SensorGlucose, [relay.Id], TouchAt, default);

        repoint.Promoted.Should().BeEmpty("the device's reading keeps its place");
        repoint.Reidentified.Should().Equal(stamped ? [device.Id] : []);
        (await StampOfAsync(device.Id) == TouchAt).Should().Be(stamped, "a client holds the group under the copy's id only if it arrived first");
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Restoring_a_copy_stamps_the_primary_it_leaves_in_place_when_the_group_takes_another_id(
        bool copyArrivedLater, bool stamped)
    {
        var relay = Reading(DataSources.GlookoConnector, 118, "Flat", RelayLegacyId, isDuplicate: true);
        var device = Reading(DataSources.DexcomConnector, 121, direction: null, "device-reading");
        await LinkAsync(primary: device, copy: relay, copyArrivedLater);
        relay.DeletedAt = At;
        await _context.SaveChangesAsync();
        relay.DeletedAt = null;
        await _context.SaveChangesAsync();

        var repoint = await DuplicateGroupPrimaries.RepointRestoredGroupsAsync(_context, RecordType.SensorGlucose, [relay.Id], TouchAt, default);

        repoint.Promoted.Should().BeEmpty("the relay's copy does not outrank the device's reading");
        repoint.Reidentified.Should().Equal(stamped ? [device.Id] : []);
        (await StampOfAsync(device.Id) == TouchAt).Should().Be(stamped, "the group is served under the restored copy's id only if it arrived first");
    }

    [Fact]
    public async Task Deleting_and_restoring_the_primary_moves_the_group_and_back_and_stamps_who_leads_it()
    {
        var (relay, device) = await SeedGroupAsync();
        device.DeletedAt = At;
        await _context.SaveChangesAsync();

        var deleted = await InTransactionAsync(() =>
            DuplicateGroupPrimaries.RepointAwayFromAsync(_context, RecordType.SensorGlucose, [device.Id], TouchAt, default));
        deleted.Promoted.Should().Equal(relay.Id);
        deleted.Reidentified.Should().BeEmpty("a promoted primary is sent as promoted");
        (await StampOfAsync(relay.Id)).Should().Be(TouchAt);

        device.DeletedAt = null;
        await _context.SaveChangesAsync();
        var restoredAt = TouchAt.AddMinutes(1);
        var restored = await InTransactionAsync(() =>
            DuplicateGroupPrimaries.RepointRestoredGroupsAsync(_context, RecordType.SensorGlucose, [device.Id], restoredAt, default));
        restored.Promoted.Should().Equal(device.Id);
        restored.Reidentified.Should().BeEmpty();
        (await StampOfAsync(device.Id)).Should().Be(restoredAt);
    }

    [Fact]
    public async Task Deleting_a_copy_stamps_nothing_in_a_group_with_no_live_primary()
    {
        var (relay, device) = await SeedGroupAsync();
        var headless = Reading(DataSources.GlookoConnector, 118, "Flat", "headless-copy", isDuplicate: true);
        await LinkAsync(primary: Reading(DataSources.DexcomConnector, 121, null, "headless-primary"), copy: headless, copyArrivedLater: false);
        await _context.LinkedRecords.Where(l => l.RecordId != relay.Id && l.RecordId != device.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.IsPrimary, false));
        device.DeletedAt = At;
        relay.DeletedAt = At;
        headless.DeletedAt = At;
        await _context.SaveChangesAsync();
        var stamp = await StampOfAsync(device.Id);

        var repoint = await DuplicateGroupPrimaries.RepointAwayFromAsync(
            _context, RecordType.SensorGlucose, [relay.Id, headless.Id], TouchAt, default);

        repoint.Promoted.Should().BeEmpty();
        repoint.Reidentified.Should().BeEmpty();

        (await StampOfAsync(device.Id)).Should().Be(stamp, "a deleted primary is not sent again under another id");
    }

    [Fact]
    public void A_group_is_served_under_its_earliest_member_then_its_primary_then_its_lowest_id()
    {
        var (low, high) = (Guid.Parse("00000000-0000-0000-0000-000000000001"), Guid.Parse("00000000-0000-0000-0000-000000000002"));

        DuplicateGroupServing.IdentityOf([(high, At.AddSeconds(1), true), (low, At, false)]).Should().Be(low);
        DuplicateGroupServing.IdentityOf([(low, At, false), (high, At, true)]).Should().Be(high);
        DuplicateGroupServing.IdentityOf([(high, At, false), (low, At, false)]).Should().Be(low);
        DuplicateGroupServing.IdentityOf([]).Should().BeNull("a group with no live member is served under no id");
    }

    private static readonly DateTime TouchAt = At.AddDays(1);

    private async Task<T> InTransactionAsync<T>(Func<Task<T>> write)
    {
        await using var transaction = await _context.Database.BeginTransactionAsync();
        var written = await write();
        await transaction.CommitAsync();
        return written;
    }

    private async Task<DateTime> StampOfAsync(Guid id) =>
        await _context.SensorGlucose.IgnoreQueryFilters().AsNoTracking().Where(r => r.Id == id).Select(r => r.SysUpdatedAt).SingleAsync();

    private async Task<(SensorGlucoseEntity Relay, SensorGlucoseEntity Device)> SeedGroupAsync()
    {
        var relay = Reading(DataSources.GlookoConnector, 118, "Flat", RelayLegacyId, isDuplicate: true);
        var device = Reading(DataSources.DexcomConnector, 121, direction: null, "device-reading");
        await LinkAsync(primary: device, copy: relay, copyArrivedLater: false);
        return (relay, device);
    }

    private static SensorGlucoseEntity Reading(
        string source, double mgdl, string? direction, string legacyId, bool isDuplicate = false) =>
        new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            Timestamp = At,
            Mgdl = mgdl,
            Direction = direction,
            DataSource = source,
            LegacyId = legacyId,
            IsDuplicate = isDuplicate,
        };

    /// <summary>Stores both readings as one group, the copy's row created a second before or after the primary's.</summary>
    private async Task LinkAsync(SensorGlucoseEntity primary, SensorGlucoseEntity copy, bool copyArrivedLater)
    {
        _context.SensorGlucose.AddRange(primary, copy);
        var canonical = Guid.CreateVersion7();
        _context.LinkedRecords.AddRange(
            Link(canonical, copy.Id, isPrimary: false, copy.DataSource!),
            Link(canonical, primary.Id, isPrimary: true, primary.DataSource!));
        await _context.SaveChangesAsync();
        if (copyArrivedLater)
            copy.SysCreatedAt = primary.SysCreatedAt.AddSeconds(1);
        else
            primary.SysCreatedAt = copy.SysCreatedAt.AddSeconds(1);
        await _context.SaveChangesAsync();
    }

    private DeviceEventEntity DeviceEvent(string source, string legacyId)
    {
        var entity = new DeviceEventEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            Timestamp = At,
            EventType = "SiteChange",
            DataSource = source,
            LegacyId = legacyId,
            IsDuplicate = true,
        };
        _context.DeviceEvents.Add(entity);
        return entity;
    }

    private static LinkedRecordEntity Link(
        Guid canonical, Guid record, bool isPrimary, string source, RecordType type = RecordType.SensorGlucose) =>
        new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            CanonicalId = canonical,
            RecordType = RecordTypeKeys.Key(type),
            RecordId = record,
            DataSource = source,
            IsPrimary = isPrimary,
            SysCreatedAt = At,
        };
}
