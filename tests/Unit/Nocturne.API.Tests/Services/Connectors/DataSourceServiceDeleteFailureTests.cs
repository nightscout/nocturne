using Nocturne.API.Services;
using Nocturne.API.Tests.TestDoubles;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Services.Profiles;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.Services;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Connectors;

/// <summary>
/// A delete answers a failed result for a store that did not answer, whichever store raised it, and
/// leaves a defect and the caller's cancellation to the caller.
/// </summary>
[Trait("Category", "Unit")]
public class DataSourceServiceDeleteFailureTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private const string Rig = "openaps://rig";

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
    private readonly Mock<ISensorGlucoseRepository> _sensorGlucose = new();
    private readonly Mock<IDemoDataPurge> _demoPurge = new();

    public void Dispose()
    {
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    public enum Site { Connector, DataSource, Demo }

    public static TheoryData<Site, Exception> Tolerated()
    {
        var data = new TheoryData<Site, Exception>();
        foreach (var site in Enum.GetValues<Site>())
        {
            data.Add(site, new DbUpdateException("save"));
            data.Add(site, new ConnectorStoreUnavailableException("store", new DbUpdateException("save")));
        }
        return data;
    }

    public static TheoryData<Site, Exception> Escaping()
    {
        var data = new TheoryData<Site, Exception>();
        foreach (var site in Enum.GetValues<Site>())
        {
            data.Add(site, new OperationCanceledException());
            data.Add(site, new NullReferenceException());
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Tolerated))]
    public async Task AFailedStoreIsAFailedResult(Site site, Exception failure)
    {
        var result = await DeleteAsync(site, failure);

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be(DataSourceDeleteError.DeleteFailed);
        result.Error.Should().NotContain("save").And.NotContain("store");
    }

    [Theory]
    [MemberData(nameof(Escaping))]
    public async Task ACancellationOrADefectReachesTheCaller(Site site, Exception failure)
    {
        var act = () => DeleteAsync(site, failure);

        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(failure);
    }

    private async Task<DataSourceDeleteResult> DeleteAsync(Site site, Exception failure)
    {
        _sensorGlucose
            .Setup(r => r.DeleteAsync(It.IsAny<RecordSelector>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);
        _demoPurge.Setup(p => p.PurgeAsync(It.IsAny<CancellationToken>())).ThrowsAsync(failure);

        await using var context = _db.CreateContext(TenantId);
        var service = CreateService(context);
        switch (site)
        {
            case Site.Connector:
                _ = typeof(NightscoutConnectorConfiguration);
                return await service.DeleteConnectorDataAsync("nightscout");
            case Site.DataSource:
                context.ApsSnapshots.Add(new ApsSnapshotEntity
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = TenantId,
                    LegacyId = "aps-1",
                    DataSource = "other-connector",
                    Device = Rig,
                    Timestamp = DateTime.UtcNow,
                    AidAlgorithm = "Loop",
                });
                await context.SaveChangesAsync();
                return await service.DeleteDataSourceDataAsync(Rig);
            default:
                return await service.DeleteDemoDataAsync();
        }
    }

    private DataSourceService CreateService(NocturneDbContext context)
    {
        var audit = new AuditContext { SubjectId = Guid.NewGuid(), SubjectName = "admin", AuthType = "OAuthAccessToken" };
        return new DataSourceService(
            new SourceOwnedDataRepository(context.AsFactory(), audit, Mock.Of<IStatusOverrideKeeper>()),
            new SourceOwnedDataRepository(context.AsFactory(), audit, Mock.Of<IStatusOverrideKeeper>()),
            _demoPurge.Object,
            PurgingTreatments.Service,
            new ConnectorConfigurationRepository(context.AsFactory(), time: TimeProvider.System),
            _sensorGlucose.Object,
            Mock.Of<IMeterGlucoseRepository>(),
            Mock.Of<ICalibrationRepository>(),
            Mock.Of<ITherapySettingsRepository>(),
            Mock.Of<IRemoteControlRegistrationPurge>(),
            audit,
            Mock.Of<IConnectorConfigurationService>(),
            Nocturne.API.Tests.Infrastructure.ProfileActivationTestDeps.Writer(context),
            [],
            [],
            new TenantRunGuard(),
            SettableTenantAccessor.Resolved(),
            TimeProvider.System,
            NullLogger<DataSourceService>.Instance);
    }
}
