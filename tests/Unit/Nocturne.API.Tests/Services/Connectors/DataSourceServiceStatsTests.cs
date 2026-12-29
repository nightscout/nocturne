using Nocturne.API.Services;
using Nocturne.API.Tests.TestDoubles;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Services.Demo;
using Nocturne.API.Services.Profiles;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.API.Tests.Services.Connectors;

/// <summary>
/// Covers <see cref="DataSourceService.GetDataSourceStatsAsync(string, CancellationToken)"/>'s per-type attribution. Its only
/// caller (<c>ConnectorHealthService</c>) always passes a connector's data-source id, so every type
/// must resolve a row through either origin handle so the legacy uploader rows that predate the
/// <c>DataSource</c> column still count. Device status used to match on <c>Device</c> alone, which a
/// connector import never carries, so the connector's device-status count read zero.
///
/// The treatment totals also have to span exactly the types the first/last treatment timestamps do,
/// or a source reports zero treatments next to a non-null treatment time.
/// </summary>
[Trait("Category", "Unit")]
public class DataSourceServiceStatsTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private const string DataSource = "nightscout-connector";
    private const string Rig = "openaps://rig";

    private readonly SqliteTestDatabase _db;

    private readonly Mock<ISensorGlucoseRepository> _sensorGlucose = new();
    private readonly Mock<IMeterGlucoseRepository> _meterGlucose = new();
    private readonly Mock<ICalibrationRepository> _calibrations = new();
    private readonly Mock<IConnectorConfigurationService> _connectorConfig = new();

    public DataSourceServiceStatsTests()
    {
        _db = TestDbContextFactory.CreateSqlite();

        using var db = NewContext();
        db.Tenants.Add(new TenantEntity { Id = TenantId, Slug = "test" });
        db.SaveChanges();
    }

    public void Dispose()
    {
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private NocturneDbContext NewContext() => _db.CreateContext(TenantId);

    private DataSourceService CreateService(NocturneDbContext context, ISourceOwnedDataReader? reader = null) => new(
        reader ?? new SourceOwnedDataRepository(context.AsFactory(), new AuditContext(), Mock.Of<IStatusOverrideKeeper>()),
        new SourceOwnedDataRepository(context.AsFactory(), new AuditContext(), Mock.Of<IStatusOverrideKeeper>()),
        new DemoDataPurgeRepository(context.AsFactory(), TimeProvider.System, Mock.Of<IServiceScopeFactory>(), Mock.Of<IStatusOverrideKeeper>()),
        PurgingTreatments.Service,
        new ConnectorConfigurationRepository(context.AsFactory(), time: TimeProvider.System),
        _sensorGlucose.Object,
        _meterGlucose.Object,
        _calibrations.Object,
        Mock.Of<ITherapySettingsRepository>(),
        Mock.Of<IRemoteControlRegistrationPurge>(),
        new AuditContext(),
        _connectorConfig.Object,
        Nocturne.API.Tests.Infrastructure.ProfileActivationTestDeps.Writer(context),
        [],
        [],
        new TenantRunGuard(),
        SettableTenantAccessor.Resolved(),
        TimeProvider.System,
        NullLogger<DataSourceService>.Instance);

    private void SeedApsSnapshot(string? dataSource, string? device, DateTime timestamp)
    {
        using var db = NewContext();
        db.ApsSnapshots.Add(new ApsSnapshotEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            DataSource = dataSource,
            Device = device,
            Timestamp = timestamp,
            AidAlgorithm = "Loop",
        });
        db.SaveChanges();
    }

    private async Task<DataSourceStats> StatsFor(string dataSource)
    {
        await using var ctx = NewContext();
        return await CreateService(ctx).GetDataSourceStatsAsync(dataSource);
    }

    [Fact]
    public async Task Stats_AttributeAnImportedSnapshotToItsConnector()
    {
        // The shape DeviceStatusDecomposer writes for a connector import: Device is the rig string the
        // uploader reported, DataSource is the connector id.
        SeedApsSnapshot(DataSource, Rig, DateTime.UtcNow);

        var stats = await StatsFor(DataSource);

        stats.TypeBreakdown.Should().Contain(new KeyValuePair<string, long>("DeviceStatus", 1));
        stats.TypeBreakdownLast24Hours.Should().Contain(new KeyValuePair<string, int>("DeviceStatus", 1));
    }

    [Fact]
    public async Task Stats_ExcludeSnapshotsFromAnotherDataSource()
    {
        SeedApsSnapshot("glooko", Rig, DateTime.UtcNow);

        var stats = await StatsFor(DataSource);

        stats.TypeBreakdown.Should().NotContainKey("DeviceStatus");
    }

    [Fact]
    public async Task Stats_StillAttributeALegacyUploaderSnapshotByDevice()
    {
        // A direct v1 devicestatus upload carries no DataSource, so Device is the only handle on it.
        SeedApsSnapshot(null, DataSource, DateTime.UtcNow);

        var stats = await StatsFor(DataSource);

        stats.TypeBreakdown.Should().Contain(new KeyValuePair<string, long>("DeviceStatus", 1));
    }

    [Fact]
    public async Task Stats_CountOnlyRecentSnapshotsIn24HourBreakdown()
    {
        SeedApsSnapshot(DataSource, Rig, DateTime.UtcNow);
        SeedApsSnapshot(DataSource, Rig, DateTime.UtcNow.AddHours(-25));

        var stats = await StatsFor(DataSource);

        stats.TypeBreakdown.Should().Contain(new KeyValuePair<string, long>("DeviceStatus", 2));
        stats.TypeBreakdownLast24Hours.Should().Contain(new KeyValuePair<string, int>("DeviceStatus", 1));
    }

    [Fact]
    public async Task Stats_DateALegacyUploaderTreatmentThatOnlyCarriesDevice()
    {
        // A direct v1 treatment upload carries no DataSource, so the row counts toward the totals
        // through its Device — the first/last treatment times have to resolve it the same way.
        SeedBolus(null, DataSource, DateTime.UtcNow);

        var stats = await StatsFor(DataSource);

        stats.TotalTreatments.Should().Be(1);
        stats.LastTreatmentTime.Should().NotBeNull();
        stats.FirstTreatmentTime.Should().NotBeNull();
    }

    [Fact]
    public async Task Stats_CountTempBasalsAmongTheTreatments()
    {
        // Temp basals date the treatment window, so they have to be in the totals it belongs to.
        SeedTempBasal(DataSource, DateTime.UtcNow);

        var stats = await StatsFor(DataSource);

        stats.TypeBreakdown.Should().Contain(new KeyValuePair<string, long>("TempBasals", 1));
        stats.TotalTreatments.Should().Be(1);
        stats.TreatmentsLast24Hours.Should().Be(1);
        stats.LastTreatmentTime.Should().NotBeNull();
    }

    [Fact]
    public async Task Stats_CountBGChecksAmongTheTreatments()
    {
        SeedBGCheck(DataSource, DateTime.UtcNow);

        var stats = await StatsFor(DataSource);

        stats.TypeBreakdown.Should().Contain(new KeyValuePair<string, long>("BGChecks", 1));
        stats.TotalTreatments.Should().Be(1);
        stats.TreatmentsLast24Hours.Should().Be(1);
        stats.LastTreatmentTime.Should().NotBeNull();
    }

    [Fact]
    public async Task Stats_TotalTheEightTreatmentTypesAndBreakDownEveryCountedTypeInOrder()
    {
        var now = DateTime.UtcNow;
        using (var db = NewContext())
        {
            db.AddRange(
                new SensorGlucoseEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, DataSource = DataSource, Timestamp = now, Mgdl = 100 },
                new MeterGlucoseEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, DataSource = DataSource, Timestamp = now, Mgdl = 100 },
                new CalibrationEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, DataSource = DataSource, Timestamp = now },
                new BolusEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, DataSource = DataSource, Timestamp = now, Insulin = 1 },
                new CarbIntakeEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, DataSource = DataSource, Timestamp = now, Carbs = 10 },
                new BolusCalculationEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, DataSource = DataSource, Timestamp = now },
                new NoteEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, DataSource = DataSource, Timestamp = now, Text = "note" },
                new DeviceEventEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, DataSource = DataSource, Timestamp = now, EventType = "SiteChange" },
                new BGCheckEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, DataSource = DataSource, Timestamp = now, Glucose = 100 },
                new TempBasalEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, DataSource = DataSource, Timestamp = now, Rate = 0.5, Origin = "pump" },
                new BasalInjectionEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, DataSource = DataSource, Timestamp = now, Units = 10 },
                new ApsSnapshotEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, DataSource = DataSource, Timestamp = now, AidAlgorithm = "Loop" },
                new PumpSnapshotEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, DataSource = DataSource, Timestamp = now },
                new UploaderSnapshotEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, DataSource = DataSource, Timestamp = now },
                new StateSpanEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, Source = DataSource, StartTimestamp = now, Category = "PumpMode", State = "Automatic" },
                new ProfileActivationEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, DataSource = DataSource, Timestamp = now, Phase = "Requested", Origin = "Uploader", BaseProfileName = "Day" });
            db.SaveChanges();
        }

        var stats = await StatsFor(DataSource);

        stats.TotalTreatments.Should().Be(8);
        stats.TreatmentsLast24Hours.Should().Be(8);
        stats.TypeBreakdown.Select(t => (t.Key, t.Value)).Should().Equal(
            ("Glucose", 1L), ("ManualBG", 1L), ("Calibrations", 1L), ("Boluses", 1L), ("CarbIntake", 1L),
            ("BolusCalculations", 1L), ("DeviceEvents", 1L), ("BGChecks", 1L), ("Notes", 1L), ("DeviceStatus", 3L),
            ("TempBasals", 1L), ("BasalInjections", 1L), ("StateSpans", 2L));
    }

    [Fact]
    public async Task Stats_SayWhetherGlucoseOrATreatmentEverArrived()
    {
        var at = DateTime.UtcNow.AddDays(-90);
        SeedApsSnapshot("status-only", Rig, at);
        SeedBolus("treatment", null, at);
        using (var db = NewContext())
        {
            db.AddRange(
                new SensorGlucoseEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, DataSource = "sensor", Timestamp = at, Mgdl = 100 },
                new MeterGlucoseEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, DataSource = "meter", Timestamp = at, Mgdl = 100 });
            db.SaveChanges();
        }

        (await StatsFor("sensor")).HasGlucoseOrTreatment.Should().BeTrue();
        (await StatsFor("meter")).HasGlucoseOrTreatment.Should().BeTrue();
        (await StatsFor("treatment")).HasGlucoseOrTreatment.Should().BeTrue();
        var statusOnly = await StatsFor("status-only");
        statusOnly.TotalItems.Should().Be(1);
        statusOnly.HasGlucoseOrTreatment.Should().BeFalse();
    }

    private void SeedBolus(string? dataSource, string? device, DateTime timestamp)
    {
        using var db = NewContext();
        db.Boluses.Add(new BolusEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            DataSource = dataSource,
            Device = device,
            Timestamp = timestamp,
            Insulin = 1.5,
        });
        db.SaveChanges();
    }

    private void SeedTempBasal(string? dataSource, DateTime startTimestamp)
    {
        using var db = NewContext();
        db.TempBasals.Add(new TempBasalEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            DataSource = dataSource,
            Timestamp = startTimestamp,
            Rate = 0.5,
            Origin = "pump",
        });
        db.SaveChanges();
    }

    private void SeedBGCheck(string? dataSource, DateTime timestamp)
    {
        using var db = NewContext();
        db.BGChecks.Add(new BGCheckEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            DataSource = dataSource,
            Timestamp = timestamp,
            Glucose = 100,
        });
        db.SaveChanges();
    }

    [Fact]
    public async Task OfSeveralSourcesOnlyThoseWithRowsAreReadAndTheRestAreZero()
    {
        SeedApsSnapshot("held-connector", null, DateTime.UtcNow.AddHours(-1));
        await using var ctx = NewContext();
        var reader = new Mock<SourceOwnedDataRepository>(
            ctx.AsFactory(), new AuditContext(), Mock.Of<IStatusOverrideKeeper>(), null!, null!) { CallBase = true };
        reader
            .Setup(r => r.SourcesWithStatsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<string> { "held-connector" });

        var stats = await CreateService(ctx, reader.Object).GetDataSourceStatsAsync(["held-connector", "absent-connector"]);

        stats.Keys.Should().BeEquivalentTo("held-connector", "absent-connector");
        stats["held-connector"].Should().BeEquivalentTo(await StatsFor("held-connector"));
        stats["held-connector"].TotalItems.Should().Be(1);
        stats["absent-connector"].Should().BeEquivalentTo(await StatsFor("absent-connector"));
        reader.Verify(r => r.StatsBySourceAsync("absent-connector", It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
