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
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Services.Demo.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.API.Tests.Services.Connectors;

/// <summary>
/// A demo reset has to leave the tables empty. The purge used to run under the soft-delete query
/// filter, so any record a visitor had deleted survived the reset and could then be neither read nor
/// purged. It also matched device status on <c>Device</c>, which the demo feed sets to the Trio rig
/// name — so the seeded shape here is the one both demo writers actually produce.
/// </summary>
[Trait("Category", "Unit")]
public class DataSourceServiceDeleteDemoDataTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private readonly SqliteTestDatabase _db;

    private readonly Mock<ISensorGlucoseRepository> _sensorGlucose = new();
    private readonly Mock<IMeterGlucoseRepository> _meterGlucose = new();
    private readonly Mock<ICalibrationRepository> _calibrations = new();
    private readonly Mock<IConnectorConfigurationService> _connectorConfig = new();

    public DataSourceServiceDeleteDemoDataTests()
    {
        _db = TestDbContextFactory.CreateSqlite();

        using var db = NewContext();
        db.Tenants.Add(new TenantEntity { Id = TenantId, Slug = "demo" });
        db.SaveChanges();
    }

    public void Dispose()
    {
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private NocturneDbContext NewContext() => _db.CreateContext(TenantId);

    private DataSourceService CreateService(NocturneDbContext context) => new(
        new SourceOwnedDataRepository(context.AsFactory(), new AuditContext(), Mock.Of<IStatusOverrideKeeper>()),
        new SourceOwnedDataRepository(context.AsFactory(), new AuditContext(), Mock.Of<IStatusOverrideKeeper>()),
        new DemoDataPurgeRepository(context.AsFactory(), TimeProvider.System, Mock.Of<IServiceScopeFactory>(), Mock.Of<IStatusOverrideKeeper>()),
        PurgingTreatments.Service,
        new ConnectorConfigurationRepository(context.AsFactory(), time: TimeProvider.System),
        _sensorGlucose.Object,
        _meterGlucose.Object,
        _calibrations.Object,
        Mock.Of<IRemoteControlRegistrationPurge>(),
        new AuditContext(),
        _connectorConfig.Object,
        Nocturne.API.Tests.Infrastructure.ProfileActivationTestDeps.Writer(context),
        [],
        [],
        TimeProvider.System,
        NullLogger<DataSourceService>.Instance);

    /// <summary>One already-soft-deleted demo record of every type the purge covers.</summary>
    private void SeedSoftDeletedDemoData()
    {
        var deletedAt = DateTime.UtcNow;
        var timestamp = DateTime.UtcNow;

        using var db = NewContext();
        db.MeterGlucose.Add(new MeterGlucoseEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            DataSource = DataSources.DemoService,
            Timestamp = timestamp,
            Mgdl = 118,
            DeletedAt = deletedAt,
        });
        db.Boluses.Add(new BolusEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            DataSource = DataSources.DemoService,
            Timestamp = timestamp,
            Insulin = 1,
            DeletedAt = deletedAt,
        });
        db.CarbIntakes.Add(new CarbIntakeEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            DataSource = DataSources.DemoService,
            Timestamp = timestamp,
            Carbs = 20,
            DeletedAt = deletedAt,
        });
        db.BGChecks.Add(new BGCheckEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            DataSource = DataSources.DemoService,
            Timestamp = timestamp,
            Glucose = 100,
            DeletedAt = deletedAt,
        });
        db.Notes.Add(new NoteEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            DataSource = DataSources.DemoService,
            Timestamp = timestamp,
            Text = "note",
            DeletedAt = deletedAt,
        });
        db.DeviceEvents.Add(new DeviceEventEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            DataSource = DataSources.DemoService,
            Timestamp = timestamp,
            EventType = "SiteChange",
            DeletedAt = deletedAt,
        });
        db.BolusCalculations.Add(new BolusCalculationEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            DataSource = DataSources.DemoService,
            Timestamp = timestamp,
            DeletedAt = deletedAt,
        });
        db.TempBasals.Add(new TempBasalEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            DataSource = DataSources.DemoService,
            Timestamp = timestamp,
            Rate = 0.5,
            Origin = "pump",
            DeletedAt = deletedAt,
        });
        // Both demo writers stamp DataSource = demo-service and leave Device as the Trio rig name:
        // the seeder through DeviceStatusDecomposer, the realtime tick through the V4 endpoints.
        db.ApsSnapshots.Add(new ApsSnapshotEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            DataSource = DataSources.DemoService,
            Device = DemoDeviceStatusGenerator.DeviceName,
            Timestamp = timestamp,
            AidAlgorithm = "Trio",
            DeletedAt = deletedAt,
        });
        db.StateSpans.Add(new StateSpanEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            Source = DataSources.DemoService,
            Category = "PumpMode",
            State = "Automatic",
            StartTimestamp = timestamp,
        });
        db.SaveChanges();
    }

    [Fact]
    public async Task DeleteDemoData_PurgesSoftDeletedRecords()
    {
        SeedSoftDeletedDemoData();

        await using (var ctx = NewContext())
        {
            var result = await CreateService(ctx).DeleteDemoDataAsync();

            result.Success.Should().BeTrue();
            result.DeletedCounts.Should().Contain(new KeyValuePair<string, long>("Glucose", 1));
            result.DeletedCounts.Should().Contain(new KeyValuePair<string, long>("Treatments", 8));
            result.DeletedCounts.Should().Contain(new KeyValuePair<string, long>("DeviceStatus", 1));
        }

        await using var assert = NewContext();
        (await assert.MeterGlucose.IgnoreQueryFilters().CountAsync()).Should().Be(0);
        (await assert.Boluses.IgnoreQueryFilters().CountAsync()).Should().Be(0);
        (await assert.CarbIntakes.IgnoreQueryFilters().CountAsync()).Should().Be(0);
        (await assert.BGChecks.IgnoreQueryFilters().CountAsync()).Should().Be(0);
        (await assert.Notes.IgnoreQueryFilters().CountAsync()).Should().Be(0);
        (await assert.DeviceEvents.IgnoreQueryFilters().CountAsync()).Should().Be(0);
        (await assert.BolusCalculations.IgnoreQueryFilters().CountAsync()).Should().Be(0);
        (await assert.TempBasals.IgnoreQueryFilters().CountAsync()).Should().Be(0);
        (await assert.ApsSnapshots.IgnoreQueryFilters().CountAsync()).Should().Be(0);
        (await assert.StateSpans.IgnoreQueryFilters().CountAsync()).Should().Be(0);
    }
}
