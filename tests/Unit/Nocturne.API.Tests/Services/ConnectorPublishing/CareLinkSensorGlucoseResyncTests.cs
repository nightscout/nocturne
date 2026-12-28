using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.ConnectorPublishing;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Connectors.CareLink.Mappers;
using Nocturne.Connectors.CareLink.Models;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Uploads;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.ConnectorPublishing;

/// <summary>
/// CareLink readings published through <see cref="GlucosePublisher"/> into a real repository on SQLite, as
/// consecutive syncs reporting overlapping windows.
/// </summary>
[Trait("Category", "Unit")]
public class CareLinkSensorGlucoseResyncTests : IDisposable
{
    private static readonly Guid Tenant = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly DateTime LastUpload = new(2026, 6, 10, 9, 2, 0, DateTimeKind.Utc);

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly SensorGlucoseRepository _repository;
    private readonly GlucosePublisher _publisher;

    public CareLinkSensorGlucoseResyncTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(Tenant);
        _context = _db.CreateContext();
        var audit = new AuditContext { IsSystem = true };
        _repository = new SensorGlucoseRepository(
            new TestNocturneDbContextFactory(_context), Mock.Of<IDuplicateLinker>(), audit,
            NullLogger<SensorGlucoseRepository>.Instance, TimeProvider.System);
        _publisher = new GlucosePublisher(
            Mock.Of<IEntryService>(),
            Mock.Of<IDecomposedEntryKeys>(),
            new WithdrawnReadings(Mock.Of<IDecomposedEntryKeys>(), NullLogger<WithdrawnReadings>.Instance),
            _repository,
            Mock.Of<IMeterGlucoseRepository>(),
            Mock.Of<ICalibrationRepository>(),
            Mock.Of<IPatientDeviceStamper>(),
            audit,
            new PublishSkipTally(),
            new SettableTenantAccessor(),
            Mock.Of<IDocumentProcessingService>(),
            TimeProvider.System, Mock.Of<IRejectedUploadRecorder>(), NullLogger<GlucosePublisher>.Instance);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private async Task<List<SensorGlucose>> SyncAsync(DateTime? silentSince, params (string Time, int Sg)[] readings)
    {
        var data = new CareLinkData
        {
            MedicalDeviceFamily = "780G",
            Sgs = [.. readings.Select(r => new CareLinkSensorGlucose { Sg = r.Sg, Datetime = $"2026-06-10T{r.Time}:00", Kind = "SG" })],
            LastSGTrend = "DOWN",
        };
        data.LastSG = data.Sgs[^1];
        var mapped = new CareLinkSensorGlucoseMapper(NullLogger.Instance).Map(data, pumpOffsetMs: 0, silentSince);
        mapped.ForEach(r => r.DataSource = DataSources.CareLinkConnector);
        (await _publisher.PublishSensorGlucoseAsync(mapped, DataSources.CareLinkConnector, WriteOrigin.Live)).Should().BeTrue();
        return [.. (await _repository.GetAsync(null, null, null, null)).OrderBy(r => r.Timestamp)];
    }

    [Fact]
    public async Task Repeated_syncs_of_a_silent_pump_keep_one_row_per_reading()
    {
        var first = await SyncAsync(LastUpload, ("08:55", 60), ("09:00", 55));
        var again = await SyncAsync(LastUpload, ("08:55", 60), ("09:00", 55));

        again.Select(r => (r.Id, r.LegacyId, r.CreatedAt)).Should().Equal(first.Select(r => (r.Id, r.LegacyId, r.CreatedAt)))
            .And.HaveCount(2);
    }

    /// <summary>The pump uploads again, with nothing new from the sensor: the old reading is no more current than it was.</summary>
    [Fact]
    public async Task A_reading_stored_after_a_silence_stays_marked_when_the_pump_is_back()
    {
        await SyncAsync(LastUpload, ("09:00", 55));
        var stored = await SyncAsync(null, ("09:00", 55));

        StoredAfterSilence.Is(stored.Should().ContainSingle().Subject).Should().BeTrue();
    }

    /// <summary>An edit through v1 or v3 builds the reading from the entry, which does not carry the mark.</summary>
    [Fact]
    public async Task An_edit_keeps_the_mark()
    {
        var reading = (await SyncAsync(LastUpload, ("09:00", 55))).Single();
        reading.Mgdl = 57;
        reading.AdditionalProperties = null;

        await _repository.UpdateAsync(reading.Id, reading, WriteOrigin.Live);

        var edited = (await _repository.GetAsync(null, null, null, null)).Single();
        edited.Mgdl.Should().Be(57);
        StoredAfterSilence.Is(edited).Should().BeTrue();
    }

    [Fact]
    public async Task A_reading_stored_while_the_pump_uploads_stays_unmarked_and_keeps_its_arrow_through_a_silence()
    {
        var first = (await SyncAsync(null, ("09:00", 55))).Single();
        var later = await SyncAsync(null, ("09:00", 55), ("09:05", 58));
        var silent = await SyncAsync(LastUpload.AddMinutes(5), ("09:00", 55), ("09:05", 58));

        later[0].Direction.Should().Be(GlucoseDirection.SingleDown);
        silent[0].Direction.Should().Be(GlucoseDirection.SingleDown);
        silent[0].CreatedAt.Should().Be(first.CreatedAt);
        StoredAfterSilence.Is(silent[0]).Should().BeFalse();
    }
}
