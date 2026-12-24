using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>
/// A live pull by the Nightscout connector over a reading another uploader stored, through the real
/// decomposer and stores: the reading keeps its source, it is announced inside the pull so that write-back
/// skips it, and the next pull is still applied.
/// </summary>
[Trait("Category", "Unit")]
public class EntryDecomposerPulledRecordTests : IDisposable
{
    private const long At = 1_780_000_000_000;

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly List<(string? Source, bool Pulled)> _updated = [];
    private readonly EntryDecomposer _decomposer;

    public EntryDecomposerPulledRecordTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(Guid.Parse("00000000-0000-0000-0000-000000000001"));
        _context = _db.CreateContext();
        var factory = new TestNocturneDbContextFactory(_context);
        var audit = new AuditContext();
        var sink = new Mock<IDataEventSink<Entry>>();
        sink.Setup(s => s.OnUpdatedAsync(It.IsAny<Entry>(), It.IsAny<CancellationToken>()))
            .Callback<Entry, CancellationToken>((entry, _) => _updated.Add((entry.DataSource, NightscoutPull.IsUnderWay)))
            .Returns(Task.CompletedTask);
        _decomposer = EntryDecomposerDoubles.Build(
            sensorGlucose: new SensorGlucoseRepository(
                factory, Mock.Of<IDuplicateLinker>(), audit, NullLogger<SensorGlucoseRepository>.Instance, TimeProvider.System, entrySink: sink.Object),
            meterGlucose: new MeterGlucoseRepository(factory, audit, NullLogger<MeterGlucoseRepository>.Instance, entrySink: sink.Object),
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
    [InlineData("sgv", false)]
    [InlineData("sgv", true)]
    [InlineData("mbg", false)]
    [InlineData("mbg", true)]
    public async Task EachPullIsApplied_AndAnnouncedAsAPullUnderTheReadingsOwnSource(string type, bool batch)
    {
        await WriteAsync(Reading(type, 100, "xdrip"), WriteOrigin.Backfill, batch);

        using var pull = NightscoutPull.Begin();
        await WriteAsync(Reading(type, 120, DataSources.NightscoutConnector), WriteOrigin.Live, batch);

        (await StoredAsync(type)).Should().Be((120, "xdrip", false));

        await WriteAsync(Reading(type, 140, DataSources.NightscoutConnector), WriteOrigin.Live, batch);

        (await StoredAsync(type)).Should().Be((140, "xdrip", false));
        _updated.Should().Equal(("xdrip", true), ("xdrip", true));
    }

    [Theory]
    [InlineData("loop")]
    [InlineData(DataSources.NightscoutConnector)]
    public async Task AnotherUploadersResendIsNoPull_WhateverSourceItsBodyClaims(string claimed)
    {
        await WriteAsync(Reading("sgv", 100, "xdrip"), WriteOrigin.Backfill, batch: true);

        await WriteAsync(Reading("sgv", 120, claimed), WriteOrigin.Live, batch: true);

        (await StoredAsync("sgv")).Should().Be((120, "xdrip", true));
        _updated.Should().Equal(("xdrip", false));
    }

    private static Entry Reading(string type, double value, string source) => new()
    {
        Id = "entry-1",
        Type = type,
        Mills = At,
        Device = "cgm",
        DataSource = source,
        Sgv = type == "sgv" ? value : null,
        Mbg = type == "mbg" ? value : null,
    };

    private async Task<(double Mgdl, string? DataSource, bool WrittenLive)> StoredAsync(string type)
    {
        if (type == "sgv")
        {
            var sensor = await _context.SensorGlucose.AsNoTracking().SingleAsync();
            return (sensor.Mgdl, sensor.DataSource, sensor.WrittenLive);
        }

        var meter = await _context.MeterGlucose.AsNoTracking().SingleAsync();
        return (meter.Mgdl, meter.DataSource, meter.WrittenLive);
    }

    private async Task WriteAsync(Entry entry, WriteOrigin origin, bool batch)
    {
        if (batch)
            await _decomposer.DecomposeBatchAsync([entry], origin);
        else
            await _decomposer.DecomposeAsync(entry, origin);
    }
}
