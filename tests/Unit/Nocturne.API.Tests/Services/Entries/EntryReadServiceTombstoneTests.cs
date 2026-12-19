using Microsoft.Extensions.Logging;
using Nocturne.API.Services.Entries;
using Nocturne.API.Services.Platform;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Entries;

/// <summary>
/// The deleted entries an id names are those of every entry table, under the id and, for a uuid, under
/// the ObjectId form an older v1 POST served it as.
/// </summary>
[Trait("Category", "Unit")]
public class EntryReadServiceTombstoneTests
{
    private const string Uuid = "0b6f7e4a-1c2d-4e3f-8a9b-0c1d2e3f4a5b";

    private readonly Mock<ISensorGlucoseRepository> _sgRepo = new();
    private readonly Mock<IMeterGlucoseRepository> _mgRepo = new();
    private readonly Mock<ICalibrationRepository> _calRepo = new();
    private readonly EntryReadService _sut;

    public EntryReadServiceTombstoneTests()
    {
        _sgRepo.Setup(r => r.GetTombstonesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _mgRepo.Setup(r => r.GetTombstonesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _calRepo.Setup(r => r.GetTombstonesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var demoMode = new Mock<IDemoModeService>();
        demoMode.Setup(d => d.IsEnabled).Returns(false);
        _sut = new EntryReadService(
            _sgRepo.Object,
            _mgRepo.Object,
            _calRepo.Object,
            new DemoReadScope(demoMode.Object, new SettableTenantAccessor()), Mock.Of<IDecomposedEntryKeys>(),
            Mock.Of<ILogger<EntryReadService>>());
    }

    private static StoredTombstone Tombstone(string table) => new(table, Guid.NewGuid(), null, DeletedByUser: true);

    [Fact]
    public async Task GetTombstonesAsync_UnionsEveryEntryTable()
    {
        var sensor = Tombstone("sensor_glucose");
        var meter = Tombstone("meter_glucose");
        var calibration = Tombstone("calibrations");
        _sgRepo.Setup(r => r.GetTombstonesAsync("e1", It.IsAny<CancellationToken>())).ReturnsAsync([sensor]);
        _mgRepo.Setup(r => r.GetTombstonesAsync("e1", It.IsAny<CancellationToken>())).ReturnsAsync([meter]);
        _calRepo.Setup(r => r.GetTombstonesAsync("e1", It.IsAny<CancellationToken>())).ReturnsAsync([calibration]);

        (await _sut.GetTombstonesAsync("e1")).Should().BeEquivalentTo([sensor, meter, calibration]);
    }

    [Fact]
    public async Task GetTombstonesAsync_AUuid_IsAlsoLookedUpInItsObjectIdForm()
    {
        var underObjectId = Tombstone("sensor_glucose");
        _sgRepo.Setup(r => r.GetTombstonesAsync(MongoObjectId.Coerce(Uuid)!, It.IsAny<CancellationToken>()))
            .ReturnsAsync([underObjectId]);

        (await _sut.GetTombstonesAsync(Uuid)).Should().Equal(underObjectId);
    }

    [Fact]
    public async Task GetTombstonesAsync_AnIdThatIsNotAUuid_IsLookedUpOnlyAsGiven()
    {
        await _sut.GetTombstonesAsync("e1");

        _sgRepo.Verify(r => r.GetTombstonesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GetTombstonesAsync_ARowFoundUnderBothForms_IsAnsweredOnce()
    {
        var both = Tombstone("sensor_glucose");
        _sgRepo.Setup(r => r.GetTombstonesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([both]);

        (await _sut.GetTombstonesAsync(Uuid)).Should().Equal(both);
    }

    [Fact]
    public async Task GetTombstonesAsync_ALiveInvalidReading_IsNamedAsOneTheSystemDeleted()
    {
        var reading = new SensorGlucose
        {
            Id = Guid.NewGuid(),
            CorrelationId = Guid.NewGuid(),
            Mgdl = 40,
            Quality = SensorGlucoseQuality.Invalid,
        };
        _sgRepo.Setup(r => r.GetByLegacyIdAsync("e1", It.IsAny<CancellationToken>())).ReturnsAsync(reading);

        (await _sut.GetTombstonesAsync("e1")).Should().Equal(
            new StoredTombstone("sensor_glucose", reading.Id, reading.CorrelationId, DeletedByUser: false));
        (await _sut.GetByIdAsync("e1")).Should().BeNull();
    }

    [Fact]
    public async Task GetTombstonesAsync_ALiveTrustedReading_IsNotNamed()
    {
        var reading = new SensorGlucose { Id = Guid.NewGuid(), Mgdl = 40, Quality = SensorGlucoseQuality.Uncertain };
        _sgRepo.Setup(r => r.GetByLegacyIdAsync("e1", It.IsAny<CancellationToken>())).ReturnsAsync(reading);

        (await _sut.GetTombstonesAsync("e1")).Should().BeEmpty();
        (await _sut.GetByIdAsync("e1")).Should().NotBeNull();
    }
}
