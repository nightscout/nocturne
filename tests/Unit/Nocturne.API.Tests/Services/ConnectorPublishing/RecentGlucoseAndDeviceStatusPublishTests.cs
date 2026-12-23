using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.TestDoubles;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.ConnectorPublishing;
using Nocturne.API.Tests.Services.DeviceStatuses;
using Nocturne.API.Tests.Services.Entries;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.ConnectorPublishing;

/// <summary>
/// The recent path a catch-up hands records below its cursor to. Device statuses: it writes what nothing
/// stored holds under the record's id, and leaves the rest as stored. Entries: it also writes again one
/// the source changed since it was stored.
/// </summary>
[Trait("Category", "Unit")]
public class RecentGlucoseAndDeviceStatusPublishTests : IDisposable
{
    private const string Source = "nightscout-connector";

    private readonly NocturneDbContext _context;

    public RecentGlucoseAndDeviceStatusPublishTests()
    {
        _context = TestDbContextFactory.CreateInMemoryContext();
        _context.TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    }

    public void Dispose()
    {
        _context.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task Entries_nothing_holds_and_entries_the_source_changed_are_written()
    {
        var publisher = RealGlucosePublisher();
        await publisher.PublishEntriesAsync(
            [Sgv("sgv-stored", 1700000000000, 120), Sgv("sgv-deleted", 1700000300000, 125)], Source, WriteOrigin.Live);
        var deleted = _context.SensorGlucose.Single(e => e.LegacyId == "sgv-deleted");
        deleted.DeletedAt = DateTime.UtcNow;
        _context.Entry(deleted).Property("DeletedByUser").CurrentValue = true;
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var written = await publisher.PublishRecentEntriesAsync(
            [
                Sgv("sgv-stored", 1700000000000, 999),
                Sgv("sgv-deleted", 1700000300000, 125),
                Sgv("sgv-backfilled", 1700000600000, 130),
            ],
            Source, WriteOrigin.Live);

        written.Should().Be(2);
        _context.SensorGlucose.Select(e => e.LegacyId).Should().BeEquivalentTo(["sgv-stored", "sgv-backfilled"]);
        _context.SensorGlucose.Single(e => e.LegacyId == "sgv-stored").Mgdl.Should().Be(999,
            "the source changed the reading since it was stored");
    }

    [Fact]
    public async Task A_reading_edited_in_nocturne_keeps_the_edit_while_the_source_copy_is_unchanged()
    {
        var publisher = RealGlucosePublisher();
        await publisher.PublishEntriesAsync([Sgv("sgv-edited", 1700000000000, 120)], Source, WriteOrigin.Live);
        _context.SensorGlucose.Single(e => e.LegacyId == "sgv-edited").Mgdl = 150;
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var written = await publisher.PublishRecentEntriesAsync([Sgv("sgv-edited", 1700000000000, 120)], Source, WriteOrigin.Live);

        written.Should().Be(0);
        _context.SensorGlucose.Single(e => e.LegacyId == "sgv-edited").Mgdl.Should().Be(150);

        written = await publisher.PublishRecentEntriesAsync([Sgv("sgv-edited", 1700000000000, 130)], Source, WriteOrigin.Live);

        written.Should().Be(1);
        _context.ChangeTracker.Clear();
        _context.SensorGlucose.Single(e => e.LegacyId == "sgv-edited").Mgdl.Should().Be(130,
            "once the source changes the reading, the source wins");
    }

    [Fact]
    public async Task A_calibration_edited_in_nocturne_keeps_the_edit_while_the_source_copy_is_unchanged()
    {
        static Entry Calibration() => new()
        {
            Id = "cal-edited", Type = "cal", Mills = 1700000000000, Slope = 850, Intercept = 32000, Scale = 1, DataSource = Source,
        };
        var publisher = RealGlucosePublisher();
        await publisher.PublishEntriesAsync([Calibration()], Source, WriteOrigin.Live);
        _context.Calibrations.Single(e => e.LegacyId == "cal-edited").Slope = 900;
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var written = await publisher.PublishRecentEntriesAsync([Calibration()], Source, WriteOrigin.Live);

        written.Should().Be(0);
        _context.Calibrations.Single(e => e.LegacyId == "cal-edited").Slope.Should().Be(900);
    }

    [Theory]
    [InlineData("Uncertain", null, "Invalid", null)]
    [InlineData(null, "G7:Errors/info2", null, "G7:Errors/info3")]
    [InlineData(null, null, "Invalid", null)]
    [InlineData("Invalid", null, null, null)]
    public async Task A_revised_quality_or_sensor_status_is_written_again(
        string? quality, string? sensorStatus, string? revisedQuality, string? revisedSensorStatus)
    {
        var publisher = RealGlucosePublisher();
        var first = Sgv("sgv-flagged", 1700000000000, 120);
        first.Quality = quality;
        first.SensorStatus = sensorStatus;
        await publisher.PublishEntriesAsync([first], Source, WriteOrigin.Live);
        _context.ChangeTracker.Clear();

        var unchanged = Sgv("sgv-flagged", 1700000000000, 120);
        unchanged.Quality = quality;
        unchanged.SensorStatus = sensorStatus;
        (await publisher.PublishRecentEntriesAsync([unchanged], Source, WriteOrigin.Live)).Should().Be(0);

        var revised = Sgv("sgv-flagged", 1700000000000, 120);
        revised.Quality = revisedQuality;
        revised.SensorStatus = revisedSensorStatus;
        (await publisher.PublishRecentEntriesAsync([revised], Source, WriteOrigin.Live)).Should().Be(1);

        _context.ChangeTracker.Clear();
        var stored = _context.SensorGlucose.Single(e => e.LegacyId == "sgv-flagged");
        stored.SensorStatus.Should().Be(revisedSensorStatus);
        stored.Quality.Should().Be(revisedQuality);
    }

    [Fact]
    public async Task An_entry_only_another_source_holds_is_not_written()
    {
        var publisher = RealGlucosePublisher();
        var other = Sgv("sgv-shared", 1700000000000, 120);
        other.DataSource = "xdrip";
        await publisher.PublishEntriesAsync([other], "xdrip", WriteOrigin.Live);
        _context.ChangeTracker.Clear();

        var written = await publisher.PublishRecentEntriesAsync([Sgv("sgv-shared", 1700000000000, 180)], Source, WriteOrigin.Live);

        written.Should().Be(0);
        _context.SensorGlucose.Single().Mgdl.Should().Be(120);
    }

    [Fact]
    public async Task An_entry_the_user_deleted_stays_deleted_when_the_source_changes_it()
    {
        var publisher = RealGlucosePublisher();
        await publisher.PublishEntriesAsync([Sgv("sgv-deleted", 1700000000000, 120)], Source, WriteOrigin.Live);
        var deleted = _context.SensorGlucose.Single(e => e.LegacyId == "sgv-deleted");
        deleted.DeletedAt = DateTime.UtcNow;
        _context.Entry(deleted).Property("DeletedByUser").CurrentValue = true;
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var written = await publisher.PublishRecentEntriesAsync([Sgv("sgv-deleted", 1700000000000, 180)], Source, WriteOrigin.Live);

        written.Should().Be(0);
        _context.SensorGlucose.Should().BeEmpty();
    }

    [Fact]
    public async Task An_invalid_entry_nothing_holds_is_not_written()
    {
        var publisher = RealGlucosePublisher();
        var invalid = Sgv("sgv-invalid", 1700000000000, 120);
        invalid.IsValid = false;

        var written = await publisher.PublishRecentEntriesAsync([invalid], Source, WriteOrigin.Live);

        written.Should().Be(0);
        _context.SensorGlucose.IgnoreQueryFilters().Should().BeEmpty();
    }

    [Fact]
    public async Task Only_device_statuses_no_snapshot_holds_are_written()
    {
        var deviceStatuses = new Mock<IDeviceStatusService>();
        deviceStatuses.Setup(d => d.HasLegacyKeyedSnapshot(It.IsAny<DeviceStatus>())).Returns(true);
        var created = new List<string?>();
        deviceStatuses
            .Setup(d => d.CreateDeviceStatusesAsync(
                It.IsAny<IReadOnlyList<DeviceStatus>>(), It.IsAny<string?>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<DeviceStatus>, string?, WriteOrigin, CancellationToken>(
                (statuses, _, _, _) => created.AddRange(statuses.Select(ds => ds.Id)))
            .ReturnsAsync([]);
        var pump = new Mock<IPumpSnapshotRepository>();
        pump.Setup(r => r.GetHeldLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HeldLegacyIds(new HashSet<string> { "ds-pump" }, new HashSet<string>()));
        var uploader = new Mock<IUploaderSnapshotRepository>();
        uploader.Setup(r => r.GetHeldLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HeldLegacyIds(new HashSet<string> { "ds-uploader" }, new HashSet<string>()));
        var aps = new Mock<IApsSnapshotRepository>();
        aps.Setup(r => r.GetHeldLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(HeldLegacyIds.None);
        var publisher = DevicePublisher(deviceStatuses.Object, aps.Object, pump.Object, uploader.Object);

        var written = await publisher.PublishRecentDeviceStatusAsync(
            [new DeviceStatus { Id = "ds-pump" }, new DeviceStatus { Id = "ds-uploader" }, new DeviceStatus { Id = "ds-late" }],
            Source, WriteOrigin.Live);

        written.Should().Be(1);
        created.Should().Equal("ds-late");
    }

    /// <summary>
    /// Nightscout 15.0.7 and later give a written-back copy a <c>_id</c> of their own, so the copy is
    /// held under the identifier it comes back with, the key write-back sent.
    /// </summary>
    [Fact]
    public async Task A_written_back_entry_is_held_under_the_identifier_it_returns_with()
    {
        var publisher = RealGlucosePublisher();
        await publisher.PublishEntriesAsync([Sgv("dexcom_7f3c2a91", 1700000000000, 120)], Source, WriteOrigin.Live);
        _context.ChangeTracker.Clear();
        var echo = Sgv("66f0a1b2c3d4e0f6a7b8c9d0", 1700000000000, 120);
        echo.UpstreamIdentifier = "dexcom_7f3c2a91";

        var written = await publisher.PublishRecentEntriesAsync([echo], Source, WriteOrigin.Live);

        written.Should().Be(0);
        _context.SensorGlucose.Select(e => e.LegacyId).Should().Equal("dexcom_7f3c2a91");
    }

    /// <summary>
    /// Write-back sends a uuid legacy id upstream as its 24-hex prefix, so a copy pulled back with no
    /// identifier names the reading only by that prefix.
    /// </summary>
    [Fact]
    public async Task A_written_back_entry_is_held_under_the_prefix_its_uuid_is_written_back_as()
    {
        var publisher = RealGlucosePublisher();
        var uuid = Guid.Parse("7f3c2a91-4b5d-4e6f-8a9b-0c1d2e3f4a5b");
        await publisher.PublishEntriesAsync([Sgv(uuid.ToString(), 1700000000000, 120)], Source, WriteOrigin.Live);
        _context.ChangeTracker.Clear();

        var written = await publisher.PublishRecentEntriesAsync(
            [Sgv(MongoObjectId.FromGuid(uuid), 1700000000000, 120)], Source, WriteOrigin.Live);

        written.Should().Be(0);
        _context.SensorGlucose.Select(e => e.LegacyId).Should().Equal(uuid.ToString());
    }

    [Fact]
    public async Task A_written_back_device_status_is_held_under_the_identifier_it_returns_with()
    {
        var deviceStatuses = new Mock<IDeviceStatusService>();
        deviceStatuses.Setup(d => d.HasLegacyKeyedSnapshot(It.IsAny<DeviceStatus>())).Returns(true);
        var decomposed = new List<string?>();
        deviceStatuses
            .Setup(d => d.CreateDeviceStatusesAsync(
                It.IsAny<IReadOnlyList<DeviceStatus>>(), It.IsAny<string?>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<DeviceStatus>, string?, WriteOrigin, CancellationToken>(
                (statuses, _, _, _) => decomposed.AddRange(statuses.Select(ds => ds.Id)))
            .ReturnsAsync([]);
        var aps = new Mock<IApsSnapshotRepository>();
        aps.Setup(r => r.GetHeldLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> ids, CancellationToken _) =>
                new HeldLegacyIds(ids.Where(i => i == "loop_status_42").ToHashSet(), new HashSet<string>()));
        var pump = new Mock<IPumpSnapshotRepository>();
        pump.Setup(r => r.GetHeldLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(HeldLegacyIds.None);
        var uploader = new Mock<IUploaderSnapshotRepository>();
        uploader.Setup(r => r.GetHeldLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(HeldLegacyIds.None);
        var publisher = DevicePublisher(deviceStatuses.Object, aps.Object, pump.Object, uploader.Object);

        var written = await publisher.PublishRecentDeviceStatusAsync(
            [
                new DeviceStatus { Id = "66f0a1b2c3d4e0f6a7b8c9d0", UpstreamIdentifier = "loop_status_42" },
                new DeviceStatus { Id = "ds-late" },
            ],
            Source, WriteOrigin.Live);

        written.Should().Be(1);
        decomposed.Should().Equal("ds-late");
    }

    [Fact]
    public async Task A_device_status_under_the_prefix_of_a_held_uuid_legacy_id_is_held()
    {
        const string uuid = "0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f";
        const string prefix = "0198c2a41f3b7c2d9e55ffff";
        var deviceStatuses = new Mock<IDeviceStatusService>();
        deviceStatuses.Setup(d => d.HasLegacyKeyedSnapshot(It.IsAny<DeviceStatus>())).Returns(true);
        var decomposed = new List<string?>();
        deviceStatuses
            .Setup(d => d.CreateDeviceStatusesAsync(
                It.IsAny<IReadOnlyList<DeviceStatus>>(), It.IsAny<string?>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<DeviceStatus>, string?, WriteOrigin, CancellationToken>(
                (statuses, _, _, _) => decomposed.AddRange(statuses.Select(ds => ds.Id)))
            .ReturnsAsync([]);
        var aps = new Mock<IApsSnapshotRepository>();
        aps.Setup(r => r.ResolveUuidLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new WireLegacyId(prefix, uuid)]);
        aps.Setup(r => r.GetHeldLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> ids, CancellationToken _) =>
                new HeldLegacyIds(ids.Where(i => i == uuid).ToHashSet(), new HashSet<string>()));
        var pump = new Mock<IPumpSnapshotRepository>().HoldingNothing<IPumpSnapshotRepository, PumpSnapshot>();
        var uploader = new Mock<IUploaderSnapshotRepository>().HoldingNothing<IUploaderSnapshotRepository, UploaderSnapshot>();
        var publisher = DevicePublisher(deviceStatuses.Object, aps.Object, pump.Object, uploader.Object);

        var written = await publisher.PublishRecentDeviceStatusAsync(
            [new DeviceStatus { Id = prefix }, new DeviceStatus { Id = "ds-late" }], Source, WriteOrigin.Live);

        written.Should().Be(1);
        decomposed.Should().Equal("ds-late");
    }

    [Theory]
    [MemberData(nameof(StoreFailureTests.StoreFailures), MemberType = typeof(StoreFailureTests))]
    public async Task A_lookup_that_hits_a_store_failure_writes_nothing_and_reports_the_failure(Exception failure)
    {
        var deviceStatuses = new Mock<IDeviceStatusService>();
        deviceStatuses.Setup(d => d.HasLegacyKeyedSnapshot(It.IsAny<DeviceStatus>())).Returns(true);
        var aps = new Mock<IApsSnapshotRepository>();
        aps.Setup(r => r.GetHeldLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);
        var publisher = DevicePublisher(
            deviceStatuses.Object, aps.Object, Mock.Of<IPumpSnapshotRepository>(), Mock.Of<IUploaderSnapshotRepository>());

        var written = await publisher.PublishRecentDeviceStatusAsync(
            [new DeviceStatus { Id = "ds-late" }], Source, WriteOrigin.Live);

        written.Should().BeNull();
        deviceStatuses.Verify(d => d.HasLegacyKeyedSnapshot(It.IsAny<DeviceStatus>()));
        deviceStatuses.VerifyNoOtherCalls();
    }

    [Theory]
    [MemberData(nameof(StoreFailureTests.Defects), MemberType = typeof(StoreFailureTests))]
    public async Task A_lookup_that_hits_a_defect_propagates_it(Exception defect)
    {
        var deviceStatuses = new Mock<IDeviceStatusService>();
        deviceStatuses.Setup(d => d.HasLegacyKeyedSnapshot(It.IsAny<DeviceStatus>())).Returns(true);
        var aps = new Mock<IApsSnapshotRepository>();
        aps.Setup(r => r.GetHeldLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(defect);
        var publisher = DevicePublisher(
            deviceStatuses.Object, aps.Object, Mock.Of<IPumpSnapshotRepository>(), Mock.Of<IUploaderSnapshotRepository>());

        var act = () => publisher.PublishRecentDeviceStatusAsync(
            [new DeviceStatus { Id = "ds-late" }], Source, WriteOrigin.Live);

        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(defect);
        deviceStatuses.Verify(d => d.HasLegacyKeyedSnapshot(It.IsAny<DeviceStatus>()));
        deviceStatuses.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_device_status_that_yields_no_snapshot_is_not_decomposed()
    {
        var extras = new Mock<IDeviceStatusExtrasRepository>();
        var aps = new Mock<IApsSnapshotRepository>();
        var pump = new Mock<IPumpSnapshotRepository>();
        var uploader = new Mock<IUploaderSnapshotRepository>();
        var decomposer = DeviceStatusDecomposerDoubles.Build(
            aps.Object, pump.Object, uploader.Object, extras.Object);
        var publisher = DevicePublisher(WritingDeviceStatusService.Over(decomposer), aps.Object, pump.Object, uploader.Object);

        var written = await publisher.PublishRecentDeviceStatusAsync(
            [new DeviceStatus { Id = "ds-xdrip", Mills = 1700000000000, Connect = new { }, XDripJs = new XDripJsStatus() }],
            Source, WriteOrigin.Live);

        written.Should().Be(0);
        extras.VerifyNoOtherCalls();
        aps.VerifyNoOtherCalls();
        pump.VerifyNoOtherCalls();
        uploader.VerifyNoOtherCalls();
    }

    private static Entry Sgv(string id, long mills, double sgv) =>
        new() { Id = id, Type = "sgv", Mills = mills, Sgv = sgv, DataSource = Source };

    private static DevicePublisher DevicePublisher(
        IDeviceStatusService deviceStatuses,
        IApsSnapshotRepository aps,
        IPumpSnapshotRepository pump,
        IUploaderSnapshotRepository uploader) =>
        new(deviceStatuses, Mock.Of<IDeviceEventRepository>(), Mock.Of<IPatientDeviceStamper>(), new TestAuditActor(),
            aps, Mock.Of<IPatientDeviceRepository>(), pump, uploader, new PublishSkipTally(),
            new SettableTenantAccessor(), Mock.Of<IDocumentProcessingService>(), NullLogger<DevicePublisher>.Instance);

    private GlucosePublisher RealGlucosePublisher()
    {
        var ctxFactory = new TestNocturneDbContextFactory(_context);
        var audit = new TestAuditActor();
        var sensorGlucose = new SensorGlucoseRepository(
            ctxFactory, Mock.Of<IDuplicateLinker>(), audit, NullLogger<SensorGlucoseRepository>.Instance, TimeProvider.System);
        var meterGlucose = new MeterGlucoseRepository(ctxFactory, audit, NullLogger<MeterGlucoseRepository>.Instance);
        var calibration = new CalibrationRepository(ctxFactory, audit, NullLogger<CalibrationRepository>.Instance);

        var entryService = WritingEntryService.Over(sensorGlucose, meterGlucose, calibration, audit);

        return new GlucosePublisher(
            entryService, new DecomposedEntryKeys(ctxFactory, TimeProvider.System), sensorGlucose, meterGlucose, calibration, Mock.Of<IPatientDeviceStamper>(),
            audit, new PublishSkipTally(), new SettableTenantAccessor(), Mock.Of<IDocumentProcessingService>(), TimeProvider.System, NullLogger<GlucosePublisher>.Instance);
    }
}
