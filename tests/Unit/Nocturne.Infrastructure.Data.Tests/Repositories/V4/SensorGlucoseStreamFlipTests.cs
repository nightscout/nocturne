using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Services.Deduplication;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>
/// A reading that a stream flip makes canonical has its modified stamp moved, so a modified-since
/// reader is sent it, and is announced like a new reading when the flip is inline. A reading a flip
/// demotes is never stamped. A walk stamps only when it is asked to, and announces nothing.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "SensorGlucose")]
public class SensorGlucoseStreamFlipTests : IDisposable
{
    private static readonly Guid TestTenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly DateTime At = new(2026, 11, 17, 2, 0, 0, DateTimeKind.Utc);

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly SensorGlucoseRepository _glucose;
    private readonly CapturingSink _sink = new();
    private readonly CapturingChanges _changes = new();
    private readonly Guid _firstDevice;
    private readonly Guid _secondDevice;
    private readonly Guid _thirdDevice;
    private Guid _third;

    public SensorGlucoseStreamFlipTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TestTenantId);
        _context = _db.CreateContext();
        _context.TenantId = TestTenantId;
        _firstDevice = SeedDevice(rank: 1);
        _secondDevice = SeedDevice(rank: 2);
        _thirdDevice = SeedDevice(rank: 3);

        var dedupContext = _db.CreateContext();
        dedupContext.TenantId = TestTenantId;
        _glucose = new SensorGlucoseRepository(
            new TestNocturneDbContextFactory(_context),
            DeduplicationModules.Linker(dedupContext.AsFactory()),
            new TestAuditActor(),
            NullLogger<SensorGlucoseRepository>.Instance, TimeProvider.System,
            _changes,
            _sink);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private Guid SeedDevice(int rank)
    {
        var id = Guid.NewGuid();
        _context.PatientDevices.Add(new PatientDeviceEntity
        {
            Id = id,
            TenantId = TestTenantId,
            DeviceCategory = "CGM",
            Manufacturer = "Test",
            Model = $"CGM {rank}",
            IsCurrent = true,
            Rank = rank,
        });
        _context.SaveChanges();
        return id;
    }

    private static SensorGlucose Reading(string source, int minute, double mgdl, Guid device, string? syncId = null) => new()
    {
        Id = Guid.CreateVersion7(),
        Timestamp = At.AddMinutes(minute),
        Mgdl = mgdl,
        DataSource = source,
        Device = "sensor",
        PatientDeviceId = device,
        SyncIdentifier = syncId,
        LegacyId = syncId is null ? null : $"legacy-{syncId}",
    };

    /// <summary>
    /// One bucket holding a reading of the first-ranked device, which wins, one of the second, and one
    /// of the third, which no change here makes canonical.
    /// </summary>
    private async Task<(SensorGlucose Ahead, SensorGlucose Behind)> TwoStreamsAsync(
        string? syncId = null, string behindSource = "b-cgm")
    {
        var ahead = await _glucose.CreateAsync(Reading("a-cgm", 0, 120, _firstDevice, syncId), WriteOrigin.Live);
        var behind = await _glucose.CreateAsync(Reading(behindSource, 1, 130, _secondDevice), WriteOrigin.Live);
        _third = (await _glucose.CreateAsync(Reading("c-cgm", 2, 140, _thirdDevice), WriteOrigin.Live)).Id;
        (await ShownAsync()).Should().Equal(ahead.Id);
        await Task.Delay(20);
        _sink.Created.Clear();
        _changes.Created.Clear();
        _changes.Reset();
        return (ahead, behind);
    }

    private async Task<List<Guid>> ShownAsync() =>
        await _context.SensorGlucose.AsNoTracking()
            .Where(e => e.DeletedAt == null && !e.IsDuplicate && !e.IsSecondaryStream)
            .Select(e => e.Id)
            .ToListAsync();

    private async Task<DateTime> StampAsync(Guid id) =>
        await _context.SensorGlucose.AsNoTracking().IgnoreQueryFilters().Where(e => e.Id == id).Select(e => e.SysUpdatedAt).SingleAsync();

    private async Task<bool> SecondaryAsync(Guid id) =>
        await _context.SensorGlucose.AsNoTracking().IgnoreQueryFilters().Where(e => e.Id == id).Select(e => e.IsSecondaryStream).SingleAsync();

    private async Task RerankAsync(int first = 2, int second = 1)
    {
        await _context.PatientDevices.Where(d => d.Id == _firstDevice).ExecuteUpdateAsync(s => s.SetProperty(d => d.Rank, first));
        await _context.PatientDevices.Where(d => d.Id == _secondDevice).ExecuteUpdateAsync(s => s.SetProperty(d => d.Rank, second));
    }

    [Fact]
    public async Task An_update_that_hands_the_bucket_over_stamps_and_announces_the_promoted_reading_only()
    {
        var (ahead, behind) = await TwoStreamsAsync();
        var before = await StampAsync(behind.Id);
        ahead.Mgdl = 0;

        await _glucose.UpdateAsync(ahead.Id, ahead, WriteOrigin.Live);

        (await ShownAsync()).Should().Equal(behind.Id);
        (await StampAsync(behind.Id)).Should().BeAfter(before);
        _changes.Created.Should().Equal(behind.Id);
        _sink.Created.Should().ContainSingle();
        _changes.Batches.Should().Be(2, "the update is one change, and the promoted reading is announced in another");
    }

    [Fact]
    public async Task An_update_that_changes_no_flag_announces_no_promotion()
    {
        var (_, behind) = await TwoStreamsAsync();
        behind.Mgdl = 131;

        await _glucose.UpdateAsync(behind.Id, behind, WriteOrigin.Live);

        _changes.Created.Should().BeEmpty();
        _changes.Batches.Should().Be(1);
    }

    [Fact]
    public async Task A_reading_of_the_stream_not_shown_is_announced_neither_when_stored_nor_when_edited()
    {
        var (ahead, behind) = await TwoStreamsAsync();

        await _glucose.CreateAsync(Reading("b-cgm", 3, 135, _secondDevice), WriteOrigin.Live);
        behind.Mgdl = 131;
        await _glucose.UpdateAsync(behind.Id, behind, WriteOrigin.Live);
        ahead.Mgdl = 121;
        await _glucose.UpdateAsync(ahead.Id, ahead, WriteOrigin.Live);

        _sink.Created.Should().BeEmpty();
        _sink.Updated.Should().ContainSingle().Which.Entry.Sgv.Should().Be(121);
    }

    [Fact]
    public async Task An_edit_here_of_a_reading_pulled_from_nightscout_is_not_announced_as_that_pull()
    {
        var pulled = await _glucose.CreateAsync(Reading(DataSources.NightscoutConnector, 0, 120, _firstDevice), WriteOrigin.Live);
        pulled.Mgdl = 121;

        await _glucose.UpdateAsync(pulled.Id, pulled, WriteOrigin.Live);

        _sink.Updated.Should().ContainSingle().Which.AsPull.Should().BeFalse("the upstream holds the old value");
    }

    [Fact]
    public async Task A_promoted_reading_pulled_from_nightscout_is_announced_as_that_pull()
    {
        var (ahead, behind) = await TwoStreamsAsync(behindSource: DataSources.NightscoutConnector);
        var underWay = false;
        _sink.OnCreated = () => underWay = NightscoutPull.IsUnderWay;
        ahead.Mgdl = 0;

        await _glucose.UpdateAsync(ahead.Id, ahead, WriteOrigin.Live);

        (await ShownAsync()).Should().Equal(behind.Id);
        underWay.Should().BeTrue("the upstream the reading came from still holds it");
    }

    [Fact]
    public async Task A_write_that_finds_a_stale_flag_announces_the_reading_it_promotes()
    {
        var (_, behind) = await TwoStreamsAsync();
        await RerankAsync();
        _changes.Created.Clear();

        var written = await _glucose.CreateAsync(Reading("a-cgm", 3, 150, _firstDevice), WriteOrigin.Live);

        (await ShownAsync()).Should().Equal(behind.Id);
        _changes.Created.Should().BeEquivalentTo([written.Id, behind.Id]);
    }

    [Fact]
    public async Task A_restored_reading_that_becomes_canonical_is_announced_once()
    {
        var (ahead, behind) = await TwoStreamsAsync();
        await RerankAsync();
        await _glucose.RecomputeStreamsAsync(stampPromoted: false);
        (await ShownAsync()).Should().Equal(behind.Id);
        await _glucose.DeleteAsync(ahead.Id, WriteOrigin.Live);
        await RerankAsync(first: 1, second: 2);
        _changes.Created.Clear();

        await _glucose.RestoreAsync(ahead.Id, WriteOrigin.Live);

        (await ShownAsync()).Should().Equal(ahead.Id);
        _changes.Created.Should().Equal(ahead.Id);
    }

    [Fact]
    public async Task A_sync_key_update_that_hands_the_bucket_over_announces_the_promoted_reading()
    {
        var (ahead, behind) = await TwoStreamsAsync("sync-1");
        var before = await StampAsync(behind.Id);

        await _glucose.UpsertAsync(
            Reading("a-cgm", 0, 0, _firstDevice, "sync-1"), WriteOrigin.Live);

        (await ShownAsync()).Should().Equal(behind.Id);
        (await StampAsync(behind.Id)).Should().BeAfter(before);
        _changes.Created.Should().Equal(behind.Id);
        (await SecondaryAsync(ahead.Id)).Should().BeTrue();
    }

    [Fact]
    public async Task A_bulk_upsert_that_hands_the_bucket_over_announces_the_promoted_reading_but_not_a_written_one()
    {
        var (ahead, behind) = await TwoStreamsAsync("sync-1");
        var before = await StampAsync(behind.Id);

        await _glucose.BulkUpsertAsync([Reading("a-cgm", 0, 0, _firstDevice, "sync-1")], WriteOrigin.Live);

        (await ShownAsync()).Should().Equal(behind.Id);
        (await StampAsync(behind.Id)).Should().BeAfter(before);
        _changes.Created.Should().Equal(behind.Id);
        (await SecondaryAsync(ahead.Id)).Should().BeTrue();
    }

    [Fact]
    public async Task A_written_reading_that_becomes_canonical_is_announced_as_its_own_update_only()
    {
        var (ahead, behind) = await TwoStreamsAsync();
        behind.PatientDeviceId = _firstDevice;

        await _glucose.UpdateAsync(behind.Id, behind, WriteOrigin.Live);

        (await ShownAsync()).Should().BeEquivalentTo([ahead.Id, behind.Id]);
        _changes.Created.Should().BeEmpty("the written reading is announced as an update, not again as promoted");
    }

    [Fact]
    public async Task A_delete_that_hands_the_bucket_over_stamps_and_announces_the_promoted_reading()
    {
        var (ahead, behind) = await TwoStreamsAsync();
        var before = await StampAsync(behind.Id);

        await _glucose.DeleteAsync(ahead.Id, WriteOrigin.Live);

        (await ShownAsync()).Should().Equal(behind.Id);
        (await StampAsync(behind.Id)).Should().BeAfter(before);
        _changes.Created.Should().Equal(behind.Id);
    }

    [Fact]
    public async Task A_delete_by_selector_that_hands_the_bucket_over_stamps_and_announces_the_promoted_reading()
    {
        var (ahead, behind) = await TwoStreamsAsync();
        var before = await StampAsync(behind.Id);

        await _glucose.DeleteByTimeRangeAsync(ahead.Timestamp, ahead.Timestamp, WriteOrigin.Live);

        (await ShownAsync()).Should().Equal(behind.Id);
        (await StampAsync(behind.Id)).Should().BeAfter(before);
        _changes.Created.Should().Equal(behind.Id);
    }

    [Fact]
    public async Task A_restore_announces_the_restored_reading_and_stamps_nothing_it_demotes()
    {
        var (ahead, behind) = await TwoStreamsAsync();
        await _glucose.DeleteAsync(ahead.Id, WriteOrigin.Live);
        await Task.Delay(20);
        var promotedStamp = await StampAsync(behind.Id);
        _changes.Created.Clear();

        await _glucose.RestoreAsync(ahead.Id, WriteOrigin.Live);

        (await ShownAsync()).Should().Equal(ahead.Id);
        (await StampAsync(behind.Id)).Should().Be(promotedStamp, "a reading a flip demotes is never stamped");
        _changes.Created.Should().Equal(ahead.Id);
    }

    [Fact]
    public async Task A_requested_walk_stamps_the_promoted_reading_and_never_the_demoted_one_and_announces_nothing()
    {
        var (ahead, behind) = await TwoStreamsAsync();
        var promotedBefore = await StampAsync(behind.Id);
        var demotedBefore = await StampAsync(ahead.Id);
        await RerankAsync();

        (await _glucose.RecomputeStreamsAsync(stampPromoted: true)).Should().Be(2);

        (await ShownAsync()).Should().Equal(behind.Id);
        (await StampAsync(behind.Id)).Should().BeAfter(promotedBefore);
        (await StampAsync(ahead.Id)).Should().Be(demotedBefore);
        _changes.Created.Should().BeEmpty();
        _sink.Created.Should().BeEmpty();
    }

    [Fact]
    public async Task A_repair_walk_flips_the_flags_and_stamps_nothing()
    {
        var (ahead, behind) = await TwoStreamsAsync();
        var promotedBefore = await StampAsync(behind.Id);
        var demotedBefore = await StampAsync(ahead.Id);
        await RerankAsync();

        (await _glucose.RecomputeStreamsAsync(stampPromoted: false)).Should().Be(2);

        (await ShownAsync()).Should().Equal(behind.Id);
        (await StampAsync(behind.Id)).Should().Be(promotedBefore);
        (await StampAsync(ahead.Id)).Should().Be(demotedBefore);
        _changes.Created.Should().BeEmpty();
    }

    [Fact]
    public async Task A_repair_scope_flips_the_flags_without_stamping_and_ends_with_its_scope()
    {
        var (ahead, behind) = await TwoStreamsAsync();
        var promotedBefore = await StampAsync(behind.Id);
        await RerankAsync();
        await AddLedgerRowAsync(ISensorGlucoseRepository.RecomputeStreamsRequestedJob, DateTime.UtcNow);

        await using var transaction = await _context.Database.BeginTransactionAsync();
        using (GlucoseStreamFlags.WithoutStamping())
        {
            await GlucoseStreamFlags.AfterRowsChangedAsync(_context, [ahead.Id, behind.Id], default);
        }

        (await ShownAsync()).Should().Equal(behind.Id);
        (await StampAsync(behind.Id)).Should().Be(promotedBefore);

        await RerankAsync(first: 1, second: 2);
        await GlucoseStreamFlags.AfterRowsChangedAsync(_context, [ahead.Id, behind.Id], default);

        (await ShownAsync()).Should().Equal(ahead.Id);
        (await StampAsync(ahead.Id)).Should().BeAfter(promotedBefore);
    }

    [Fact]
    public async Task A_restore_announces_a_reading_a_stale_flag_promotes_that_it_did_not_restore()
    {
        var (_, behind) = await TwoStreamsAsync();
        await _glucose.DeleteAsync(_third, WriteOrigin.Live);
        await RerankAsync();
        _changes.Created.Clear();

        await _glucose.RestoreAsync(_third, WriteOrigin.Live);

        (await ShownAsync()).Should().Equal(behind.Id);
        _changes.Created.Should().Contain(behind.Id);
    }

    [Fact]
    public async Task An_update_that_is_not_material_announces_the_written_reading_a_stale_flag_promotes()
    {
        var (_, behind) = await TwoStreamsAsync();
        await RerankAsync();
        _changes.Created.Clear();

        await _glucose.UpdateAsync(behind.Id, behind, WriteOrigin.Live);

        (await ShownAsync()).Should().Equal(behind.Id);
        _changes.Created.Should().Equal(behind.Id);
    }

    [Fact]
    public async Task A_repair_walk_stamps_what_it_promotes_while_the_requested_walk_is_due()
    {
        var (ahead, behind) = await TwoStreamsAsync();
        var promotedBefore = await StampAsync(behind.Id);
        var demotedBefore = await StampAsync(ahead.Id);
        await RerankAsync();
        await AddLedgerRowAsync(ISensorGlucoseRepository.RecomputeStreamsRequestedJob, DateTime.UtcNow);

        (await _glucose.RecomputeStreamsAsync(stampPromoted: false)).Should().Be(2);

        (await StampAsync(behind.Id)).Should().BeAfter(promotedBefore);
        (await StampAsync(ahead.Id)).Should().Be(demotedBefore);
    }

    [Fact]
    public async Task A_repair_walk_stamps_nothing_when_no_requested_walk_is_due_or_held()
    {
        var (ahead, behind) = await TwoStreamsAsync();
        var promotedBefore = await StampAsync(behind.Id);
        var demotedBefore = await StampAsync(ahead.Id);
        await RerankAsync();
        await AddLedgerRowAsync(ISensorGlucoseRepository.RecomputeStreamsRequestedJob, null);
        await AddLedgerRowAsync(ISensorGlucoseRepository.RecomputeStreamsRepairJob, DateTime.UtcNow);

        (await _glucose.RecomputeStreamsAsync(stampPromoted: false)).Should().Be(2);

        (await StampAsync(behind.Id)).Should().Be(promotedBefore);
        (await StampAsync(ahead.Id)).Should().Be(demotedBefore);
    }

    /// <summary>
    /// A duplicate group of a device's reading and a relay's copy of it at one instant, and another
    /// stream's reading a minute on. Only the readings the rule keeps are canonical.
    /// </summary>
    private async Task<(SensorGlucoseEntity Device, SensorGlucoseEntity Copy, SensorGlucoseEntity Other, Guid Canonical)> SeedGroupAsync(
        Guid deviceReading, Guid copy, Guid other)
    {
        SensorGlucoseEntity Row(string source, int minute, Guid device, string legacyId) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = TestTenantId,
            Timestamp = At.AddMinutes(minute),
            Mgdl = 120,
            DataSource = source,
            Device = "sensor",
            PatientDeviceId = device,
            LegacyId = legacyId,
        };

        var primary = Row("a-cgm", 0, deviceReading, "legacy-device");
        var relayCopy = Row(DataSources.NightscoutConnector, 0, copy, "legacy-copy");
        var otherStream = Row("b-cgm", 1, other, "legacy-other");
        _context.SensorGlucose.AddRange(primary, relayCopy, otherStream);
        var canonical = await DuplicateGroups.LinkAsync(_context, RecordType.SensorGlucose, primary.Id, relayCopy.Id);
        return (primary, relayCopy, otherStream, canonical);
    }

    [Fact]
    public async Task A_source_delete_whose_repoint_hands_the_bucket_to_another_stream_announces_that_reading_once()
    {
        var (device, copy, other, _) = await SeedGroupAsync(_firstDevice, _thirdDevice, _secondDevice);
        (await ShownAsync()).Should().Equal(device.Id);
        var before = await StampAsync(other.Id);
        await Task.Delay(20);

        await _glucose.DeleteFromSourceAsync("a-cgm", ["legacy-device"], WriteOrigin.Live);

        (await ShownAsync()).Should().Equal(other.Id);
        (await SecondaryAsync(copy.Id)).Should().BeTrue();
        (await StampAsync(other.Id)).Should().BeAfter(before);
        _changes.Created.Should().Equal(other.Id);
    }

    [Fact]
    public async Task A_restore_whose_repoint_hands_the_bucket_to_another_stream_announces_that_reading_and_the_restored_one_once()
    {
        var (device, copy, other, _) = await SeedGroupAsync(_thirdDevice, _firstDevice, _secondDevice);
        (await ShownAsync()).Should().Equal(other.Id);
        await _glucose.DeleteFromSourceAsync("a-cgm", ["legacy-device"], WriteOrigin.Live);
        (await ShownAsync()).Should().Equal(copy.Id);
        await Task.Delay(20);
        var before = await StampAsync(other.Id);
        _changes.Created.Clear();

        await _glucose.RestoreAsync(device.Id, WriteOrigin.Live);

        (await ShownAsync()).Should().Equal(other.Id);
        (await StampAsync(other.Id)).Should().BeAfter(before);
        _changes.Created.Should().BeEquivalentTo([device.Id, other.Id], "the restored reading and the one the repoint made canonical, each once");
    }

    [Fact]
    public async Task A_repick_the_background_runs_stamps_the_reading_it_promotes_and_hands_back_no_stream_ids()
    {
        var (device, copy, other, canonical) = await SeedGroupAsync(_firstDevice, _thirdDevice, _secondDevice);
        await _context.SensorGlucose.Where(e => e.Id == device.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.DeletedAt, DateTime.UtcNow));
        var before = await StampAsync(other.Id);
        await Task.Delay(20);

        var promoted = await _context.ExecuteInTransactionAsync(
            token => DuplicateGroupPrimaries.RepickAsync(_context, RecordType.SensorGlucose, [canonical], token));

        promoted.Should().BeEquivalentTo([copy.Id], "a repick hands back the live copies made primary, not the readings a flag move made canonical");
        (await ShownAsync()).Should().Equal(other.Id);
        (await StampAsync(other.Id)).Should().BeAfter(before);
    }

    /// <summary>
    /// The insert ignores <c>IsSecondaryStream</c> (<c>GlucoseConfigurations</c>), and the stream writer recomputes
    /// only visible readings, so a hidden copy is marked secondary by hand.
    /// </summary>
    private Task MarkSecondaryAsync(Guid id) =>
        _context.SensorGlucose.Where(e => e.Id == id).ExecuteUpdateAsync(s => s.SetProperty(e => e.IsSecondaryStream, true));

    [Fact]
    public async Task A_source_delete_announces_a_copy_its_repoint_promotes_once_as_the_update_it_is()
    {
        var (_, copy, _, _) = await SeedGroupAsync(_firstDevice, _firstDevice, _secondDevice);
        await MarkSecondaryAsync(copy.Id);

        await _glucose.DeleteFromSourceAsync("a-cgm", ["legacy-device"], WriteOrigin.Live);

        (await ShownAsync()).Should().Equal(copy.Id);
        (await SecondaryAsync(copy.Id)).Should().BeFalse();
        _changes.Updated.Should().Equal(copy.Id);
        _changes.Created.Should().BeEmpty("the promoted copy is announced as an update, and not again as a promotion");
    }

    [Fact]
    public async Task A_collapsed_source_delete_announces_a_copy_its_repoint_makes_canonical_once()
    {
        var (_, copy, _, _) = await SeedGroupAsync(_firstDevice, _firstDevice, _secondDevice);
        await MarkSecondaryAsync(copy.Id);
        var fillers = Enumerable.Range(0, AuditedBulkDeleteExtensions.BroadcastMaterializationCap + 1).Select(i => new SensorGlucoseEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TestTenantId,
            Timestamp = At.AddHours(2).AddMinutes(i),
            Mgdl = 100,
            DataSource = "a-cgm",
            Device = "sensor",
            PatientDeviceId = _firstDevice,
            LegacyId = $"legacy-filler-{i}",
        }).ToList();
        _context.SensorGlucose.AddRange(fillers);
        await _context.SaveChangesAsync();

        await _glucose.DeleteFromSourceAsync(
            "a-cgm", ["legacy-device", .. fillers.Select(f => f.LegacyId!)], WriteOrigin.Live);

        (await ShownAsync()).Should().Equal(copy.Id);
        _changes.Created.Should().Equal(copy.Id);
        _changes.Updated.Should().BeEmpty("a collapsed delete sends no per-row update");
    }

    [Fact]
    public async Task An_announcement_leaves_out_a_reading_that_is_secondary_again()
    {
        var (device, _, other, _) = await SeedGroupAsync(_firstDevice, _thirdDevice, _secondDevice);
        var announcer = new Announcer(
            new TestNocturneDbContextFactory(_context), _changes, _sink);

        await announcer.AnnounceAsync([device.Id, other.Id]);

        _changes.Created.Should().BeEquivalentTo([device.Id], "the other reading is secondary, so a later change demoted it");
    }

    [Fact]
    public async Task A_flag_repair_that_changes_no_duplicate_flag_recomputes_no_bucket()
    {
        var (device, copy, other, _) = await SeedGroupAsync(_firstDevice, _thirdDevice, _secondDevice);
        await _context.SensorGlucose.Where(e => e.Id == other.Id).ExecuteUpdateAsync(s => s.SetProperty(e => e.IsSecondaryStream, false));

        var repaired = await _context.ExecuteInTransactionAsync(
            token => DuplicateGroupPrimaries.RepairFlagsAsync(_context, RecordType.SensorGlucose, [device.Id, copy.Id], token));

        repaired.Should().Be(0);
        (await SecondaryAsync(other.Id)).Should().BeFalse("only a moved duplicate flag recomputes its bucket");
    }

    [Fact]
    public async Task A_flag_repair_counts_the_duplicate_flags_it_rewrites_and_stamps_nothing()
    {
        var (device, copy, other, _) = await SeedGroupAsync(_firstDevice, _thirdDevice, _secondDevice);
        await _context.SensorGlucose.Where(e => e.Id == copy.Id).ExecuteUpdateAsync(s => s.SetProperty(e => e.IsDuplicate, false));
        var before = await StampAsync(other.Id);

        var repaired = await _context.ExecuteInTransactionAsync(
            token => DuplicateGroupPrimaries.RepairFlagsAsync(_context, RecordType.SensorGlucose, [device.Id, copy.Id], token));

        repaired.Should().Be(1);
        (await StampAsync(other.Id)).Should().Be(before);
    }

    private async Task AddLedgerRowAsync(string job, DateTime? nextDueAt)
    {
        _context.JobLedger.Add(new JobLedgerEntity
        {
            Id = Guid.CreateVersion7(),
            Job = job,
            TenantId = TestTenantId,
            NextDueAt = nextDueAt,
        });
        await _context.SaveChangesAsync();
    }

    private sealed class CapturingSink : IDataEventSink<Entry>
    {
        public List<Entry> Created { get; } = [];

        public Action? OnCreated { get; set; }

        public Task OnCreatedAsync(IReadOnlyList<Entry> items, CancellationToken ct = default)
        {
            Created.AddRange(items);
            OnCreated?.Invoke();
            return Task.CompletedTask;
        }

        public List<(Entry Entry, bool AsPull)> Updated { get; } = [];

        public Task OnUpdatedAsync(Entry item, CancellationToken ct = default)
        {
            Updated.Add((item, NightscoutPull.IsUnderWay));
            return Task.CompletedTask;
        }
    }

    private sealed class Announcer(INocturneDbContextFactory contexts, IRecordChangePublisher changes, IDataEventSink<Entry> sink)
        : SensorGlucoseRepository(
            contexts, Mock.Of<IDuplicateLinker>(), new TestAuditActor(), NullLogger<SensorGlucoseRepository>.Instance, TimeProvider.System, changes, sink)
    {
        public Task AnnounceAsync(IReadOnlyCollection<Guid> ids) => AnnouncePromotedAsync(ids, [], WriteOrigin.Live, CancellationToken.None);
    }

    private sealed class CapturingChanges : IRecordChangePublisher
    {
        public List<Guid> Created { get; } = [];

        public List<Guid> Updated { get; } = [];

        public int Batches { get; private set; }

        public void Reset() => Batches = 0;

        public Task PublishAsync(RecordsChanged batch, CancellationToken ct)
        {
            if (batch.Changes.Any(c => c.RecordType == typeof(SensorGlucose)))
                Batches++;
            Created.AddRange(batch.Changes.Where(c => c.RecordType == typeof(SensorGlucose))
                .SelectMany(c => c.Created.Select(r => ((SensorGlucose)r).Id)));
            Updated.AddRange(batch.Changes.Where(c => c.RecordType == typeof(SensorGlucose))
                .SelectMany(c => c.Updated.Select(r => ((SensorGlucose)r).Id)));
            return Task.CompletedTask;
        }
    }
}
