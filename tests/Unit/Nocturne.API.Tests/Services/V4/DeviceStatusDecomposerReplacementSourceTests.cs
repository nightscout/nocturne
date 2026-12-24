using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>
/// A device status replaced by its id keeps the data source and the patient device each of its snapshots was
/// stored with, and a snapshot the replacement adds takes the source of the stored status.
/// </summary>
[Trait("Category", "Unit")]
public class DeviceStatusDecomposerReplacementSourceTests : IDisposable
{
    private const string CareLinkStatusId = "6500000000000000000000d5";
    private const long At = 1_780_000_000_000;

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;

    public DeviceStatusDecomposerReplacementSourceTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(Guid.Parse("00000000-0000-0000-0000-000000000001"));
        _context = _db.CreateContext();
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task AReplacementThatAddsASnapshotType_GivesTheNewRowTheDocumentsStoredSource()
    {
        var decomposer = Decomposer();
        await decomposer.DecomposeBatchAsync([CareLinkStatus("WARM_UP")], "carelink-connector", WriteOrigin.Live);
        var edited = CareLinkStatus("WARM_UP");
        edited.Pump = new PumpStatus { Reservoir = 120 };

        await decomposer.ReplaceAsync(CareLinkStatusId, edited, WriteOrigin.Live);

        _context.PumpSnapshots.AsNoTracking().Single().DataSource.Should().Be("carelink-connector");
        _context.UploaderSnapshots.AsNoTracking().Single().DataSource.Should().Be("carelink-connector");
    }

    [Fact]
    public async Task AReplacement_KeepsTheStoredSourceOfEachSnapshot()
    {
        var decomposer = Decomposer();
        await decomposer.DecomposeBatchAsync([CareLinkStatus("WARM_UP")], "carelink-connector", WriteOrigin.Live);

        await decomposer.ReplaceAsync(CareLinkStatusId, CareLinkStatus("SENSOR_ERROR"), WriteOrigin.Live);

        _context.UploaderSnapshots.AsNoTracking().Single().DataSource.Should().Be("carelink-connector");
    }

    /// <summary>The document an edit writes back holds the stored battery under both keys.</summary>
    [Theory]
    [InlineData(40, 50, 50)]
    [InlineData(30, 40, 30)]
    [InlineData(40, 40, 40)]
    public async Task AReplacementWithBothBatteries_TakesTheOneThatWasEdited(int flattened, int nested, int expected)
    {
        static DeviceStatus Status(int flattened, int nested) => new()
        {
            Id = CareLinkStatusId, Mills = At, Device = "phone",
            UploaderBattery = flattened, Uploader = new UploaderStatus { Battery = nested },
        };
        var decomposer = Decomposer();
        await decomposer.DecomposeBatchAsync([Status(40, 60)], null, WriteOrigin.Live);
        _context.UploaderSnapshots.AsNoTracking().Single().Battery.Should().Be(40);

        await decomposer.ReplaceAsync(CareLinkStatusId, Status(flattened, nested), WriteOrigin.Live);

        _context.UploaderSnapshots.AsNoTracking().Single().Battery.Should().Be(expected);
    }

    [Fact]
    public async Task AReplacementThatResolvesNoDevice_LeavesThePumpLinkedToTheDeviceItHad()
    {
        var decomposer = Decomposer();
        var status = CareLinkStatus("WARM_UP");
        status.Pump = new PumpStatus { Reservoir = 120 };
        await decomposer.DecomposeBatchAsync([status], "carelink-connector", WriteOrigin.Live);
        var device = new PatientDeviceEntity { Id = Guid.CreateVersion7(), DeviceCategory = "InsulinPump", Manufacturer = "Medtronic", Model = "780G" };
        _context.PatientDevices.Add(device);
        await _context.SaveChangesAsync();
        await _context.PumpSnapshots.ExecuteUpdateAsync(s => s.SetProperty(p => p.PatientDeviceId, device.Id));
        _context.ChangeTracker.Clear();
        var edited = CareLinkStatus("WARM_UP");
        edited.Pump = new PumpStatus { Reservoir = 70 };

        await decomposer.ReplaceAsync(CareLinkStatusId, edited, WriteOrigin.Live);

        var pump = _context.PumpSnapshots.AsNoTracking().Single();
        (pump.Reservoir, pump.PatientDeviceId).Should().Be((70d, device.Id));
    }

    [Fact]
    public async Task AReplacementThatAddsALoopSnapshot_TakesTheSourceOfTheStoredPumpBeforeTheUploaders()
    {
        var decomposer = Decomposer();
        var status = CareLinkStatus("WARM_UP");
        status.Pump = new PumpStatus { Reservoir = 120 };
        await decomposer.DecomposeBatchAsync([status], "carelink-connector", WriteOrigin.Live);
        await _context.PumpSnapshots.ExecuteUpdateAsync(s => s.SetProperty(p => p.DataSource, "pump-source"));
        await _context.UploaderSnapshots.ExecuteUpdateAsync(s => s.SetProperty(u => u.DataSource, "uploader-source"));
        var edited = CareLinkStatus("WARM_UP");
        edited.Pump = new PumpStatus { Reservoir = 120 };
        edited.Loop = new LoopStatus();

        await decomposer.ReplaceAsync(CareLinkStatusId, edited, WriteOrigin.Live);

        _context.ApsSnapshots.AsNoTracking().Single().DataSource.Should().Be("pump-source");
    }

    [Fact]
    public async Task AReplacementThatAddsPumpAndUploader_TakesTheSourceOfTheStoredLoopSnapshot()
    {
        var decomposer = Decomposer();
        await decomposer.DecomposeBatchAsync(
            [new DeviceStatus { Id = CareLinkStatusId, Mills = At, Device = "loop://phone", Loop = new LoopStatus() }],
            "loop-connector", WriteOrigin.Live);
        var edited = CareLinkStatus("WARM_UP");
        edited.Cgm = null;
        edited.Loop = new LoopStatus();
        edited.Pump = new PumpStatus { Reservoir = 120 };

        await decomposer.ReplaceAsync(CareLinkStatusId, edited, WriteOrigin.Live);

        _context.PumpSnapshots.AsNoTracking().Single().DataSource.Should().Be("loop-connector");
        _context.UploaderSnapshots.AsNoTracking().Single().DataSource.Should().Be("loop-connector");
    }

    [Fact]
    public async Task AReplacementThatAddsAPumpSnapshot_TakesTheSourceOfTheStoredUploaderBeforeTheLoopSnapshots()
    {
        var decomposer = Decomposer();
        var status = CareLinkStatus("WARM_UP");
        status.Loop = new LoopStatus();
        await decomposer.DecomposeBatchAsync([status], "carelink-connector", WriteOrigin.Live);
        await _context.ApsSnapshots.ExecuteUpdateAsync(s => s.SetProperty(x => x.DataSource, "aps-source"));
        await _context.UploaderSnapshots.ExecuteUpdateAsync(s => s.SetProperty(x => x.DataSource, "uploader-source"));
        var edited = CareLinkStatus("WARM_UP");
        edited.Loop = new LoopStatus();
        edited.Pump = new PumpStatus { Reservoir = 120 };

        await decomposer.ReplaceAsync(CareLinkStatusId, edited, WriteOrigin.Live);

        _context.PumpSnapshots.AsNoTracking().Single().DataSource.Should().Be("uploader-source");
    }

    [Fact]
    public async Task AReplacementThatAddsALoopSnapshot_SkipsAStoredSnapshotWithNoSource()
    {
        var decomposer = Decomposer();
        var status = CareLinkStatus("WARM_UP");
        status.Pump = new PumpStatus { Reservoir = 120 };
        await decomposer.DecomposeBatchAsync([status], "carelink-connector", WriteOrigin.Live);
        await _context.PumpSnapshots.ExecuteUpdateAsync(s => s.SetProperty(p => p.DataSource, ""));
        var edited = CareLinkStatus("WARM_UP");
        edited.Pump = new PumpStatus { Reservoir = 120 };
        edited.Loop = new LoopStatus();

        await decomposer.ReplaceAsync(CareLinkStatusId, edited, WriteOrigin.Live);

        _context.ApsSnapshots.AsNoTracking().Single().DataSource.Should().Be("carelink-connector");
    }

    [Fact]
    public async Task AReplacementThatAddsALoopSnapshot_LeavesItWithNoSourceWhenTheStoredStatusHasNone()
    {
        var decomposer = Decomposer();
        var status = CareLinkStatus("WARM_UP");
        status.Pump = new PumpStatus { Reservoir = 120 };
        await decomposer.DecomposeBatchAsync([status], "carelink-connector", WriteOrigin.Live);
        await _context.PumpSnapshots.ExecuteUpdateAsync(s => s.SetProperty(p => p.DataSource, (string?)null));
        await _context.UploaderSnapshots.ExecuteUpdateAsync(s => s.SetProperty(u => u.DataSource, (string?)null));
        var edited = CareLinkStatus("WARM_UP");
        edited.Pump = new PumpStatus { Reservoir = 120 };
        edited.Loop = new LoopStatus();

        await decomposer.ReplaceAsync(CareLinkStatusId, edited, WriteOrigin.Live);

        _context.ApsSnapshots.AsNoTracking().Single().DataSource.Should().BeNull();
    }

    private DeviceStatusDecomposer Decomposer()
    {
        var factory = new TestNocturneDbContextFactory(_context);
        var audit = new AuditContext();
        return DeviceStatusDecomposerDoubles.Stored(
            factory,
            audit,
            new StateSpanService(
                new StateSpanRepository(factory, Mock.Of<IDuplicateLinker>(), audit, NullLogger<StateSpanRepository>.Instance),
                NullLogger<StateSpanService>.Instance));
    }

    private static DeviceStatus CareLinkStatus(string sensorState) => new()
    {
        Id = CareLinkStatusId,
        Mills = At,
        Device = "CareLink MiniMed 780G",
        Cgm = new CgmStatus { Manufacturer = "Medtronic", SensorState = sensorState },
        Uploader = new UploaderStatus { Battery = 80 },
    };
}
