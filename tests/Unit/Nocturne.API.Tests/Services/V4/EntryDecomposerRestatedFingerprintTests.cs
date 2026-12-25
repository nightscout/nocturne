using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Entries;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>
/// A connector's reading restated under an id other than its legacy id, through the real decomposer and
/// stores: the reading drops its upstream fingerprint, so the connector takes it as its new baseline.
/// </summary>
[Trait("Category", "Unit")]
public class EntryDecomposerRestatedFingerprintTests : IDisposable
{
    private const long At = 1_780_000_000_000;

    private readonly Guid _legacyId = Guid.CreateVersion7();
    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly EntryDecomposer _decomposer;

    public EntryDecomposerRestatedFingerprintTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(Guid.Parse("00000000-0000-0000-0000-000000000001"));
        _context = _db.CreateContext();
        var factory = new TestNocturneDbContextFactory(_context);
        var audit = new AuditContext();
        _decomposer = EntryDecomposerDoubles.Build(
            sensorGlucose: new SensorGlucoseRepository(
                factory, Mock.Of<IDuplicateLinker>(), audit, NullLogger<SensorGlucoseRepository>.Instance, TimeProvider.System),
            meterGlucose: new MeterGlucoseRepository(factory, audit, NullLogger<MeterGlucoseRepository>.Instance),
            calibration: new CalibrationRepository(factory, audit, NullLogger<CalibrationRepository>.Instance),
            audit: audit);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    [Theory]
    [InlineData("sgv")]
    [InlineData("mbg")]
    [InlineData("cal")]
    public async Task AnUploadNamingAReadingByTheIdReadsServeItUnder_ClearsItsFingerprint(string type)
    {
        await PulledAsync(type);

        await _decomposer.DecomposeBatchAsync([Reading(type, MongoObjectId.FromGuid(_legacyId), 130, "xdrip")], WriteOrigin.Live);

        (await StoredAsync(type)).Should().Be((130, DataSources.NightscoutConnector, null));
    }

    [Theory]
    [InlineData("sgv")]
    [InlineData("mbg")]
    [InlineData("cal")]
    public async Task AnEditOfADuplicateGroupsServedIdentity_ClearsThePrimarysFingerprint(string type)
    {
        const string identity = "507f1f77bcf86cd799439011";
        await PulledAsync(type);
        var store = new Mock<IEntryStore>();
        store.Setup(s => s.GetForEditAsync(identity, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EditedEntry(new Entry { Id = identity, Type = type }, await RowIdAsync(type)));
        var entries = new EntryService(
            store.Object, _decomposer, Mock.Of<IEntryCache>(), Mock.Of<IDocumentProcessingService>(), TimeProvider.System, NullLogger<EntryService>.Instance);

        await entries.UpdateEntryAsync(identity, Reading(type, identity, 130, "xdrip"));

        (await StoredAsync(type)).Should().Be((130, DataSources.NightscoutConnector, null));
    }

    private async Task PulledAsync(string type)
    {
        var pulled = Reading(type, _legacyId.ToString(), 100, DataSources.NightscoutConnector);
        using (UpstreamFingerprintScope.Open(new Dictionary<(string? Source, string LegacyId), string?>
        {
            [(pulled.DataSource, pulled.Id!)] = "F1",
        }))
            await _decomposer.DecomposeBatchAsync([pulled], WriteOrigin.Live);

        (await StoredAsync(type)).Should().Be((100, DataSources.NightscoutConnector, "F1"));
    }

    private static Entry Reading(string type, string id, double value, string source) => new()
    {
        Id = id,
        Type = type,
        Mills = At,
        Device = "cgm",
        DataSource = source,
        Sgv = type == "sgv" ? value : null,
        Mbg = type == "mbg" ? value : null,
        Slope = type == "cal" ? value : null,
    };

    private Task<Guid> RowIdAsync(string type) => type switch
    {
        "sgv" => _context.SensorGlucose.Select(e => e.Id).SingleAsync(),
        "mbg" => _context.MeterGlucose.Select(e => e.Id).SingleAsync(),
        _ => _context.Calibrations.Select(e => e.Id).SingleAsync(),
    };

    private async Task<(double? Value, string? DataSource, string? Fingerprint)> StoredAsync(string type)
    {
        switch (type)
        {
            case "sgv":
                var sensor = await _context.SensorGlucose.AsNoTracking().SingleAsync();
                return (sensor.Mgdl, sensor.DataSource, sensor.UpstreamFingerprint);
            case "mbg":
                var meter = await _context.MeterGlucose.AsNoTracking().SingleAsync();
                return (meter.Mgdl, meter.DataSource, meter.UpstreamFingerprint);
            default:
                var calibration = await _context.Calibrations.AsNoTracking().SingleAsync();
                return (calibration.Slope, calibration.DataSource, calibration.UpstreamFingerprint);
        }
    }
}
