using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.V4.DevOnly;
using Nocturne.API.Models.DevOnly;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.DevOnly;

/// <summary>A dev snapshot keeps why a connector's last sync failed, not only the detail text.</summary>
public class DevAdminSnapshotConnectorReasonTests : IDisposable
{
    private readonly SqliteTestDatabase _database = TestDbContextFactory.CreateSqlite();

    [Fact]
    public async Task ExportThenImportSnapshot_KeepsTheLastErrorReason()
    {
        var sourceId = Guid.CreateVersion7();
        var copyId = Guid.CreateVersion7();
        await SeedFailedConnector(sourceId);

        var exported = ThroughJson(await Export());
        var connector = exported.Tenants.Single(t => t.Tenant!.Id == sourceId).ConnectorConfigurations.Single();
        connector.LastErrorReason.Should().Be(ConnectorSyncReason.SignInFailed);

        var copy = new TenantSnapshotDto
        {
            Tenant = new TenantEntityDto { Id = copyId, Slug = "copy", DisplayName = "copy", IsActive = true },
            ConnectorConfigurations = [connector],
        };
        connector.TenantId = copyId;
        connector.Id = Guid.CreateVersion7();

        await using (var context = _database.CreateContext())
        {
            var result = await NewController(context).ImportSnapshot(
                new DevSnapshotDto { Tenants = [copy] }, CancellationToken.None);
            result.Should().BeOfType<OkObjectResult>();
        }

        (await StoredReason(copyId)).Should().Be(ConnectorSyncReason.SignInFailed);
    }

    [Fact]
    public async Task ExportThenImportScopedSnapshot_KeepsTheLastErrorReason()
    {
        var sourceId = Guid.CreateVersion7();
        var targetId = Guid.CreateVersion7();
        await SeedFailedConnector(sourceId);
        _database.SeedTenant(targetId, "target");

        var connector = ThroughJson(await Export())
            .Tenants.Single(t => t.Tenant!.Id == sourceId).ConnectorConfigurations.Single();
        connector.TenantId = targetId;
        connector.Id = Guid.CreateVersion7();

        await using (var context = _database.CreateContext())
        {
            var result = await NewController(context).ImportScopedSnapshot(
                targetId, new TenantSnapshotDto { ConnectorConfigurations = [connector] }, CancellationToken.None);
            result.Should().BeOfType<OkObjectResult>();
        }

        (await StoredReason(targetId)).Should().Be(ConnectorSyncReason.SignInFailed);
    }

    [Fact]
    public async Task ListTenants_CarriesTheLastErrorReasonOfEachConnector()
    {
        var tenantId = Guid.CreateVersion7();
        await SeedFailedConnector(tenantId);

        await using var context = _database.CreateContext();
        var result = await NewController(context).ListTenants(CancellationToken.None);

        var summaries = result.Value ?? (List<DevTenantSummaryDto>)((OkObjectResult)result.Result!).Value!;
        summaries.Single(t => t.Id == tenantId).Connectors.Single().LastErrorReason
            .Should().Be(ConnectorSyncReason.SignInFailed);
    }

    /// <summary>The snapshot travels as a file, so the import reads what the export wrote as the MVC formatter writes it.</summary>
    private static DevSnapshotDto ThroughJson(DevSnapshotDto snapshot) =>
        JsonSerializer.Deserialize<DevSnapshotDto>(JsonSerializer.Serialize(snapshot, JsonOptions), JsonOptions)!;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private async Task SeedFailedConnector(Guid tenantId)
    {
        _database.SeedTenant(tenantId, "source");
        await using var db = _database.CreateContext(tenantId);
        db.ConnectorConfigurations.Add(new ConnectorConfigurationEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ConnectorName = "dexcom",
            ConfigurationJson = "{}",
            IsHealthy = false,
            LastErrorMessage = "detail",
            LastErrorReason = ConnectorSyncReason.SignInFailed,
        });
        await db.SaveChangesAsync();
    }

    private async Task<DevSnapshotDto> Export()
    {
        await using var context = _database.CreateContext();
        var result = await NewController(context).ExportSnapshot(CancellationToken.None);
        return result.Value ?? (DevSnapshotDto)((OkObjectResult)result.Result!).Value!;
    }

    private async Task<ConnectorSyncReason?> StoredReason(Guid tenantId)
    {
        await using var verify = _database.CreateContext(tenantId);
        return (await verify.ConnectorConfigurations.SingleAsync()).LastErrorReason;
    }

    private DevAdminController NewController(NocturneDbContext context) =>
        new(
            context.AsFactory(),
            new TenantMembershipRepository(context.AsFactory(), AccountLinkRoutes.Off),
            new SubjectRepository(context.AsFactory(), AccountLinkRoutes.Off, time: TimeProvider.System),
            new PasskeyCredentialRepository(context.AsFactory()),
            Mock.Of<ISecretEncryptionService>(),
            Mock.Of<ITenantService>(),
            new MemoryCache(new MemoryCacheOptions()),
            TimeProvider.System,
            [], NullLogger<DevAdminController>.Instance);

    public void Dispose() => _database.Dispose();
}
