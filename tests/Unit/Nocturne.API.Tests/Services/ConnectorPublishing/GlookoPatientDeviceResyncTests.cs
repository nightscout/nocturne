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
    private readonly InMemoryConnectorStateStore _state;
    private readonly List<string> _listed = [];
    private bool _failsToList;
    private readonly DevicePublisher _publisher;

    public GlookoPatientDeviceResyncTests()
    {
        _context = _db.CreateContext();
        _state = new InMemoryConnectorStateStore
        {
            OnWrite = _listed.Add,
            BeforeWrite = _ =>
            {
                if (_failsToList)
                    throw new DbUpdateException("down");
            },
        };
        Explains(() => true);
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
            _state,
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

    /// <summary>What the second step of a publish does, and which devices it was given as new or compared.</summary>
    private void Explains(Func<bool> outcome) =>
        _history
            .Setup(h => h.ExplainAsync(It.IsAny<PatientDevice?>(), It.IsAny<PatientDevice>(), It.IsAny<CancellationToken>()))
            .Returns((PatientDevice? previous, PatientDevice current, CancellationToken _) =>
            {
                _explained.Add((previous is null, current.Id));
                return Task.FromResult((previous is not null && !PatientDeviceHistory.ChangesWhatItExplains(previous, current)) || outcome());
            });

    private readonly List<(bool AsNew, Guid Id)> _explained = [];

    private static PatientDevice Sent(string name, string model = "G7") => new()
    {
        Id = new Guid(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(name))),
        DeviceCategory = DeviceCategory.CGM,
        Manufacturer = "Dexcom",
        Model = model,
    };

    private async Task<bool> PublishAsync(params PatientDevice[] sent)
    {
        _explained.Clear();
        var published = await _publisher.PublishPatientDevicesAsync(sent, DataSources.GlookoConnector, WriteOrigin.Live);
        _context.ChangeTracker.Clear();
        return published;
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
            {
                explained.Add((previous, current.Id, await _context.PatientDevices.CountAsync()));
                return true;
            });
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

    public static TheoryData<string> Interruptions => ["store", "sessions", "canceled"];

    [Theory]
    [MemberData(nameof(Interruptions))]
    public async Task A_new_device_whose_records_were_not_given_to_it_is_new_to_the_next_publish_too(string interruption)
    {
        Explains(() => interruption switch
        {
            "store" => throw new DbUpdateException("down"),
            "canceled" => throw new OperationCanceledException(),
            _ => false,
        });
        var first = () => PublishAsync(Sent("a"));
        if (interruption == "canceled")
            await first.Should().ThrowAsync<OperationCanceledException>();
        else
            (await first()).Should().BeFalse("the connector then sends the device again");
        var id = _explained.Should().ContainSingle().Subject.Id;

        Explains(() => true);
        (await PublishAsync(Sent("a"))).Should().BeTrue();
        _explained.Should().Equal((true, id));

        (await PublishAsync(Sent("a"))).Should().BeTrue();
        _explained.Should().Equal((false, id));
        _state.Vendor.Should().BeEmpty();
    }

    [Fact]
    public async Task A_changed_device_whose_records_were_not_given_to_it_is_gone_through_again()
    {
        await PublishAsync(Sent("a"));
        var renamed = Sent("a");
        renamed.SerialNumber = "sn-2";
        Explains(() => throw new DbUpdateException("down"));
        (await PublishAsync(renamed)).Should().BeFalse();

        Explains(() => true);
        await PublishAsync(renamed);

        _explained.Should().ContainSingle().Which.AsNew.Should().BeTrue();
    }

    [Fact]
    public async Task An_unchanged_device_beside_an_unfinished_one_is_not_gone_through_again()
    {
        await PublishAsync(Sent("old"));
        var old = _explained.Single().Id;
        Explains(() => throw new DbUpdateException("down"));
        await PublishAsync(Sent("old"), Sent("new"));

        Explains(() => true);
        await PublishAsync(Sent("old"), Sent("new"));

        _explained.Should().HaveCount(2).And.Contain((false, old));
        _explained.Should().ContainSingle(device => device.AsNew).Which.Id.Should().NotBe(old);
    }

    [Fact]
    public async Task An_unfinished_device_is_finished_when_only_another_is_sent()
    {
        Explains(() => false);
        await PublishAsync(Sent("a"));
        var unfinished = _explained.Single().Id;

        Explains(() => true);
        await PublishAsync(Sent("b"));

        _explained.Should().HaveCount(2).And.Contain((true, unfinished));
        _state.Vendor.Should().BeEmpty();
    }

    [Fact]
    public async Task A_device_that_fails_does_not_keep_the_next_one_from_its_records()
    {
        var calls = 0;
        Explains(() => ++calls == 1 ? throw new DbUpdateException("down") : true);

        (await PublishAsync(Sent("a"), Sent("b"))).Should().BeFalse();

        _explained.Should().HaveCount(2);
        _state.Vendor.Values.Should().ContainSingle().Which.AsArray().Select(id => Guid.Parse(id!.ToString()))
            .Should().Equal(_explained[0].Id);
    }

    [Fact]
    public async Task An_unfinished_device_that_a_person_deleted_is_forgotten()
    {
        Explains(() => false);
        await PublishAsync(Sent("a"));
        await _devices.DeleteAsync(_explained.Single().Id, WriteOrigin.Live);

        await PublishAsync(Sent("b"));

        _explained.Should().ContainSingle();
        _state.Vendor.Should().ContainSingle().Which.Value.AsArray().Should().ContainSingle();
    }

    [Fact]
    public async Task No_device_is_stored_when_the_list_of_unfinished_ones_cannot_be_written()
    {
        _failsToList = true;

        (await PublishAsync(Sent("a"))).Should().BeFalse();

        (await _context.PatientDevices.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_publish_that_changes_nothing_writes_no_state()
    {
        await PublishAsync(Sent("a"));
        _listed.Clear();

        await PublishAsync(Sent("a"));

        _listed.Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("dexcom-g7-15-day")]
    public async Task The_catalog_entry_of_a_stored_device_stays(string? stored)
    {
        await PublishAsync(Sent("a"));
        var device = (await _devices.GetAllAsync()).Single();
        device.CatalogId = stored;
        await _devices.UpdateAsync(device.Id, device, WriteOrigin.Live);
        _context.ChangeTracker.Clear();
        var again = Sent("a");
        again.CatalogId = "dexcom-g7";

        await PublishAsync(again);

        (await _devices.GetAllAsync()).Single().CatalogId.Should().Be(stored);
        _state.Vendor.Should().BeEmpty();
    }

    [Fact]
    public async Task A_new_device_is_stored_with_its_catalog_entry()
    {
        var sent = Sent("a");
        sent.CatalogId = "dexcom-g7";

        await PublishAsync(sent);

        (await _devices.GetAllAsync()).Single().CatalogId.Should().Be("dexcom-g7");
    }
}
