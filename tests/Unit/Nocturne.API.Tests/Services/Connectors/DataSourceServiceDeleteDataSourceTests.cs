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
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.API.Tests.Services.Connectors;

/// <summary>
/// Covers <see cref="DataSourceService.DeleteDataSourceDataAsync"/> for the entries that data-source
/// discovery surfaces from APS snapshots. Such an entry is keyed by the rig string the uploader
/// reported while the row's DataSource names the connector that imported it, so a purge that
/// required DataSource to match — or to be null before falling back to Device — matched nothing and
/// still reported success.
/// </summary>
[Trait("Category", "Unit")]
public class DataSourceServiceDeleteDataSourceTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private const string Rig = "openaps://rig";
    private const string OtherRig = "openaps://other";
    private const string ImportingConnector = "nightscout-connector";

    private readonly SqliteTestDatabase _db;

    private readonly Mock<ISensorGlucoseRepository> _sensorGlucose = new();
    private readonly Mock<IMeterGlucoseRepository> _meterGlucose = new();
    private readonly Mock<ICalibrationRepository> _calibrations = new();
    private readonly Mock<IConnectorConfigurationService> _connectorConfig = new();

    private readonly AuditContext _auditContext = new()
    {
        SubjectId = Guid.Parse("00000000-0000-0000-0000-0000000000aa"),
        SubjectName = "admin@example.com",
        AuthType = "OAuthAccessToken",
    };

    public DataSourceServiceDeleteDataSourceTests()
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

    private DataSourceService CreateService(NocturneDbContext context) => new(
        new SourceOwnedDataRepository(context.AsFactory(), _auditContext, Mock.Of<IStatusOverrideKeeper>()),
        new SourceOwnedDataRepository(context.AsFactory(), _auditContext, Mock.Of<IStatusOverrideKeeper>()),
        new DemoDataPurgeRepository(context.AsFactory(), TimeProvider.System, Mock.Of<IServiceScopeFactory>(), Mock.Of<IStatusOverrideKeeper>()),
        PurgingTreatments.Service,
        new ConnectorConfigurationRepository(context.AsFactory(), time: TimeProvider.System),
        _sensorGlucose.Object,
        _meterGlucose.Object,
        _calibrations.Object,
        Mock.Of<ITherapySettingsRepository>(),
        Mock.Of<IRemoteControlRegistrationPurge>(),
        _auditContext,
        _connectorConfig.Object,
        Nocturne.API.Tests.Infrastructure.ProfileActivationTestDeps.Writer(context),
        [],
        [],
        new TenantRunGuard(),
        SettableTenantAccessor.Resolved(),
        TimeProvider.System,
        NullLogger<DataSourceService>.Instance);

    /// <summary>The shape DeviceStatusDecomposer writes for a connector-imported snapshot.</summary>
    private void SeedImportedSnapshot(string legacyId, string rig, DateTime? timestamp = null)
    {
        using var db = NewContext();
        db.ApsSnapshots.Add(new ApsSnapshotEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            LegacyId = legacyId,
            DataSource = ImportingConnector,
            Device = rig,
            Timestamp = timestamp ?? DateTime.UtcNow,
            AidAlgorithm = "Loop",
        });
        db.SaveChanges();
    }

    [Fact]
    public async Task DeleteDataSourceData_DeletesTheSnapshotsOfARigDiscoveredFromDeviceStatus()
    {
        SeedImportedSnapshot("aps-1", Rig);

        await using (var ctx = NewContext())
        {
            var result = await CreateService(ctx).DeleteDataSourceDataAsync(Rig);

            result.Success.Should().BeTrue();
            result.DeletedCounts.Should().Contain(new KeyValuePair<string, long>("DeviceStatus", 1));
        }

        await using var assert = NewContext();
        (await assert.ApsSnapshots.IgnoreQueryFilters().SingleAsync(a => a.LegacyId == "aps-1"))
            .DeletedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task DeleteDataSourceData_LeavesAnotherRigsSnapshotsAlone()
    {
        SeedImportedSnapshot("aps-1", Rig);
        SeedImportedSnapshot("aps-2", OtherRig);

        await using (var ctx = NewContext())
            await CreateService(ctx).DeleteDataSourceDataAsync(Rig);

        await using var assert = NewContext();
        (await assert.ApsSnapshots.IgnoreQueryFilters().SingleAsync(a => a.LegacyId == "aps-2"))
            .DeletedAt.Should().BeNull();
    }

    [Fact]
    public async Task DeleteDataSourceData_DeletesASourceWhoseLastRecordIsOlderThanTheDiscoveryWindow()
    {
        SeedImportedSnapshot(
            "aps-old", Rig, DateTime.UtcNow.AddDays(-(DataSourceService.DiscoveryWindowDays + 5)));

        await using (var ctx = NewContext())
        {
            var result = await CreateService(ctx).DeleteDataSourceDataAsync(Rig);

            result.Success.Should().BeTrue();
            result.DeletedCounts.Should().Contain(new KeyValuePair<string, long>("DeviceStatus", 1));
        }

        await using var assert = NewContext();
        (await assert.ApsSnapshots.IgnoreQueryFilters().SingleAsync(a => a.LegacyId == "aps-old"))
            .DeletedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task DeleteDataSourceData_UnknownSource_ReturnsNotFound()
    {
        await using var ctx = NewContext();

        var result = await CreateService(ctx).DeleteDataSourceDataAsync("no-such-source");

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be(Core.Models.Services.DataSourceDeleteError.NotFound);
    }
}
