using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.V4.DevOnly;
using Nocturne.API.Models.DevOnly;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.DevOnly;

[Trait("Category", "Unit")]
public sealed class DevAdminSnapshotAddressTests : IDisposable
{
    private const string Url = "http://mine.example:1337/synthetic-token?token=test-token";
    private readonly Guid _tenantId = Guid.CreateVersion7();
    private readonly SqliteTestDatabase _database = TestDbContextFactory.CreateSqlite();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Import_encrypts_addresses_immediately_and_export_reveals_them(bool scoped)
    {
        var snapshot = Snapshot(Url);
        (await Import(snapshot, scoped, new MarkingSecrets())).Should().BeOfType<OkObjectResult>();

        await using var db = _database.CreateContext(_tenantId);
        var row = await db.ConnectorConfigurations.SingleAsync();
        row.ConfigurationJson.Should().NotContain("synthetic-token").And.NotContain("test-token");
        SecretMap.Parse(row.EncryptedAddressesJson)["url"].Should().Be(MarkingSecrets.Mark + Url);
        using var revealed = ConnectorAddressStore.Reveal(
            new MarkingSecrets(), ConnectorAddresses.Of("nightscout"), row.ConfigurationJson, row.EncryptedAddressesJson, out var unreadable);
        revealed.RootElement.GetProperty("url").GetString().Should().Be(Url);
        unreadable.Should().BeEmpty();

        var result = await Controller(db, new MarkingSecrets()).ExportSnapshot(CancellationToken.None);
        var exported = result.Value ?? (DevSnapshotDto)((OkObjectResult)result.Result!).Value!;
        var exportedTenant = exported.Tenants.Single();
        JsonDocument.Parse(exportedTenant.ConnectorConfigurations.Single().ConfigurationJson)
            .RootElement.GetProperty("url").GetString().Should().Be(Url);

        (await Import(exportedTenant, scoped, new MarkingSecrets(mark: "new-key:"))).Should().BeOfType<OkObjectResult>();
        await using var verify = _database.CreateContext(_tenantId);
        SecretMap.Parse((await verify.ConnectorConfigurations.SingleAsync()).EncryptedAddressesJson)["url"]
            .Should().Be("new-key:" + Url);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Import_without_a_key_keeps_an_http_origin(bool scoped)
    {
        const string origin = "http://mine.example:1337";
        (await Import(Snapshot(origin), scoped, new MarkingSecrets(configured: false))).Should().BeOfType<OkObjectResult>();

        await using var db = _database.CreateContext(_tenantId);
        var row = await db.ConnectorConfigurations.SingleAsync();
        row.EncryptedAddressesJson.Should().BeNull();
        JsonDocument.Parse(row.ConfigurationJson).RootElement.GetProperty("url").GetString().Should().Be(origin);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Import_without_a_key_rolls_back_when_an_address_has_a_credential(bool scoped)
    {
        _database.SeedTenant(_tenantId, "target");
        await using (var seed = _database.CreateContext(_tenantId))
        {
            seed.ConnectorConfigurations.Add(new ConnectorConfigurationEntity
            {
                Id = Guid.CreateVersion7(), TenantId = _tenantId, ConnectorName = "dexcom", ConfigurationJson = "{}",
            });
            await seed.SaveChangesAsync();
        }

        var import = () => Import(Snapshot(Url), scoped, new MarkingSecrets(configured: false));
        await import.Should().ThrowAsync<SecretEncryptionNotConfiguredException>();

        await using var verify = _database.CreateContext(_tenantId);
        (await verify.ConnectorConfigurations.SingleAsync()).ConnectorName.Should().Be("dexcom");
        (await verify.Tenants.SingleAsync()).Slug.Should().Be("target");
    }

    private TenantSnapshotDto Snapshot(string url) => new()
    {
        Tenant = new TenantEntityDto { Id = _tenantId, Slug = "source", DisplayName = "Source", IsActive = true },
        ConnectorConfigurations =
        [
            new ConnectorConfigSnapshotDto
            {
                Id = Guid.CreateVersion7(), TenantId = _tenantId, ConnectorName = "nightscout",
                ConfigurationJson = JsonSerializer.Serialize(new { url }),
            },
        ],
    };

    private async Task<ActionResult> Import(TenantSnapshotDto snapshot, bool scoped, ISecretEncryptionService encryption)
    {
        await using var db = _database.CreateContext();
        if (scoped && !await db.Tenants.AnyAsync(t => t.Id == _tenantId))
            _database.SeedTenant(_tenantId, "target");
        var controller = Controller(db, encryption);
        return scoped
            ? await controller.ImportScopedSnapshot(_tenantId, snapshot, CancellationToken.None)
            : await controller.ImportSnapshot(new DevSnapshotDto { Tenants = [snapshot] }, CancellationToken.None);
    }

    private static DevAdminController Controller(NocturneDbContext db, ISecretEncryptionService encryption) => new(
        db.AsFactory(),
        new TenantMembershipRepository(db.AsFactory(), AccountLinkRoutes.Off),
        new SubjectRepository(db.AsFactory(), AccountLinkRoutes.Off, time: TimeProvider.System),
        new PasskeyCredentialRepository(db.AsFactory()),
        encryption, Mock.Of<ITenantService>(), new MemoryCache(new MemoryCacheOptions()), TimeProvider.System,
        [], NullLogger<DevAdminController>.Instance);

    public void Dispose() => _database.Dispose();
}
