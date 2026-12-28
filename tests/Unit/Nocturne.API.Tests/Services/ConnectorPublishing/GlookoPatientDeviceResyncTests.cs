using Nocturne.API.Services.Devices;
using Nocturne.API.Services.Glucose;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.ConnectorPublishing;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.ConnectorPublishing;

/// <summary>A pump Glooko sends again, after a person changed or deleted the stored one.</summary>
[Trait("Category", "Unit")]
public sealed class GlookoPatientDeviceResyncTests : IDisposable
{
    private static readonly Guid Tenant = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqliteWithTenant(Tenant);
    private readonly NocturneDbContext _context;
    private readonly PatientDeviceRepository _devices;
    private readonly Mock<IPatientDeviceHistory> _history = new();
    private readonly PublishSkipTally _skips = new();
    private readonly DevicePublisher _publisher;

    public GlookoPatientDeviceResyncTests()
    {
        _context = _db.CreateContext();
        _devices = new PatientDeviceRepository(
            new TestNocturneDbContextFactory(_context), NullLogger<PatientDeviceRepository>.Instance, TimeProvider.System);
        _publisher = new DevicePublisher(
            Mock.Of<IDeviceStatusService>(),
            Mock.Of<IDeviceEventRepository>(),
            Mock.Of<IPatientDeviceStamper>(), _history.Object, Mock.Of<IPrimaryCgm>(),
            new AuditContext(),
            Mock.Of<IApsSnapshotRepository>(),
            _devices,
            Mock.Of<IPumpSnapshotRepository>(),
            Mock.Of<IUploaderSnapshotRepository>(),
            Mock.Of<ITreatmentService>(),
            Mock.Of<IDecomposedDeviceStatusKeys>(), TimeProvider.System,
            _skips,
            new SettableTenantAccessor(),
            Mock.Of<IDocumentProcessingService>(),
            NullLogger<DevicePublisher>.Instance);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
    }

    private static GlookoSsv2Device Pump(string? brand = "Insulet", string? model = "Omnipod 5", string? serial = "sn-1", bool active = true) =>
        new() { Guid = "p1", SerialNumber = serial, Brand = brand, Model = model, ActivelyUploaded = active };

    private async Task<PatientDevice?> SyncAsync(GlookoSsv2Device pump)
    {
        var sent = new GlookoDeviceMapper(
                DataSources.GlookoConnector, OneZoneGlookoTime.Unzoned(new GlookoConnectorConfiguration()),
                NullLogger.Instance, TimeProvider.System)
            .TransformPumpsToPatientDevices([pump]).Single();
        (await _publisher.PublishPatientDevicesAsync([sent], DataSources.GlookoConnector, WriteOrigin.Live)).Should().BeTrue();
        _context.ChangeTracker.Clear();
        return await _devices.GetByIdAsync(sent.Id);
    }

    [Fact]
    public async Task What_a_person_entered_stays_where_Glooko_has_no_value()
    {
        var stored = (await SyncAsync(Pump()))!;
        var linked = new DeviceEntity { Id = Guid.CreateVersion7(), Category = "InsulinPump", Type = "Omnipod 5", Serial = "sn-1" };
        _context.Set<DeviceEntity>().Add(linked);
        await _context.SaveChangesAsync();
        stored.CatalogId = "omnipod-5";
        stored.AidAlgorithm = AidAlgorithm.Omnipod5Algorithm;
        stored.DeviceId = linked.Id;
        stored.StartDate = new DateOnly(2026, 5, 1);
        stored.EndDate = new DateOnly(2026, 12, 1);
        stored.Rank = 2;
        stored.Notes = "Spare pump";
        var edited = await _devices.UpdateAsync(stored.Id, stored, WriteOrigin.Live);

        var again = await SyncAsync(Pump());

        again.Should().BeEquivalentTo(edited, o => o.Excluding(d => d.CreatedAt).Excluding(d => d.ModifiedAt));
    }

    [Fact]
    public async Task What_Glooko_has_a_value_for_follows_Glooko()
    {
        await SyncAsync(Pump());

        var again = await SyncAsync(Pump(brand: "Tandem", model: "Mobi", active: false));

        again.Should().BeEquivalentTo(new { Manufacturer = "Tandem", Model = "Mobi", IsCurrent = false, SerialNumber = "sn-1" });
    }

    [Fact]
    public async Task A_name_Glooko_leaves_out_later_stays()
    {
        await SyncAsync(Pump());

        var again = await SyncAsync(Pump(brand: null, model: null));

        again.Should().BeEquivalentTo(new { Manufacturer = "Insulet", Model = "Omnipod 5" });
    }

    [Fact]
    public async Task A_serial_a_person_entered_stays_when_Glooko_has_none()
    {
        var stored = (await SyncAsync(Pump(serial: null)))!;
        stored.SerialNumber.Should().BeNull();
        stored.SerialNumber = "typed-in-1";
        await _devices.UpdateAsync(stored.Id, stored, WriteOrigin.Live);

        (await SyncAsync(Pump(serial: null)))!.SerialNumber.Should().Be("typed-in-1");
    }

    [Fact]
    public async Task A_device_a_person_deleted_stays_deleted_and_the_sync_succeeds()
    {
        var stored = (await SyncAsync(Pump()))!;
        await _devices.DeleteAsync(stored.Id, WriteOrigin.Live);

        (await SyncAsync(Pump())).Should().BeNull();

        _skips.SkippedDeleted.Should().Be(1);
        (await _context.PatientDevices.IgnoreQueryFilters().CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_deleted_device_whose_row_was_erased_is_not_created_again()
    {
        var stored = (await SyncAsync(Pump()))!;
        await _context.PatientDevices.IgnoreQueryFilters().ExecuteDeleteAsync();
        _context.RecreationBlocks.Add(new RecreationBlockEntity
        {
            TenantId = Tenant,
            RecordTable = "patient_devices",
            KeyKind = RecreationBlockKind.Id,
            Key = stored.Id.ToString(),
        });
        await _context.SaveChangesAsync();

        (await SyncAsync(Pump())).Should().BeNull();
    }

    [Fact]
    public async Task Each_new_device_is_given_the_records_it_explains_once_all_are_stored()
    {
        List<(PatientDevice? Previous, Guid Id, int Stored)> explained = [];
        _history
            .Setup(h => h.ExplainAsync(It.IsAny<PatientDevice?>(), It.IsAny<PatientDevice>(), It.IsAny<CancellationToken>()))
            .Returns(async (PatientDevice? previous, PatientDevice current, CancellationToken _) =>
                explained.Add((previous, current.Id, await _context.PatientDevices.CountAsync())));
        PatientDevice[] sent =
        [
            new() { Id = Guid.CreateVersion7(), DeviceCategory = DeviceCategory.InsulinPump, Manufacturer = "Insulet", Model = "Omnipod 5" },
            new() { Id = Guid.CreateVersion7(), DeviceCategory = DeviceCategory.CGM, Manufacturer = "Dexcom", Model = "G7" },
        ];

        (await _publisher.PublishPatientDevicesAsync(sent, DataSources.GlookoConnector, WriteOrigin.Live)).Should().BeTrue();

        explained.Should().Equal((null, sent[0].Id, 2), (null, sent[1].Id, 2));
    }

    [Fact]
    public async Task A_device_sent_again_is_compared_with_what_was_stored_and_a_deleted_one_is_given_nothing()
    {
        var stored = (await SyncAsync(Pump()))!;
        _history.Invocations.Clear();

        await SyncAsync(Pump(serial: "sn-2"));

        _history.Verify(h => h.ExplainAsync(
            It.Is<PatientDevice?>(d => d!.SerialNumber == "sn-1"), It.Is<PatientDevice>(d => d.SerialNumber == "sn-2"),
            It.IsAny<CancellationToken>()), Times.Once);
        await _devices.DeleteAsync(stored.Id, WriteOrigin.Live);
        _history.Invocations.Clear();
        await SyncAsync(Pump());
        _history.Invocations.Should().BeEmpty();
    }
}
