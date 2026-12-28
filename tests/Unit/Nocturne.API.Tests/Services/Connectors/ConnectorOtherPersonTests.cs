using Nocturne.API.Tests.TestDoubles;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Services.Realtime;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Connectors;

/// <summary>The answer to whose data a connector stores is about the person its account listed, and nobody else.</summary>
public class ConnectorOtherPersonTests : IDisposable
{
    private static readonly ListedPerson Ann = new("p1", "Ann");
    private static readonly ListedPerson Bob = new("p2", "Bob");

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _dbContext;
    private readonly ConnectorConfigurationRepository _configurations;
    private readonly ConnectorConfigurationService _service;

    public ConnectorOtherPersonTests()
    {
        var tenantId = Guid.CreateVersion7();
        _db = TestDbContextFactory.CreateSqlite();
        _dbContext = _db.CreateContext(tenantId);
        _dbContext.Tenants.Add(new TenantEntity { Id = tenantId, Slug = "tenant", DisplayName = "Tenant", IsActive = true });
        _dbContext.ConnectorConfigurations.Add(new ConnectorConfigurationEntity
        {
            Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectorName = "Eversense",
        });
        _dbContext.SaveChanges();
        _configurations = new ConnectorConfigurationRepository(_dbContext.AsFactory(), time: TimeProvider.System);
        _service = new ConnectorConfigurationService(
            _configurations,
            new SubjectRepository(_dbContext.AsFactory(), AccountLinkRoutes.Off, time: TimeProvider.System),
            new OAuthGrantRepository(_dbContext.AsFactory()),
            Mock.Of<ISecretEncryptionService>(),
            Mock.Of<ISignalRBroadcastService>(),
            new TestAuditActor(),
            SettableTenantAccessor.Resolved(tenantId),
            new ConfigurationBuilder().Build(),
            FixedOnlySite.Yes,
            NoPrivateOrigins.Instance,
            Mock.Of<IHostEnvironment>(),
            [],
            TimeProvider.System,
            NullLogger<ConnectorConfigurationService>.Instance);
    }

    public void Dispose()
    {
        _dbContext.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private Task KeepAsync(ListedPerson? other) => _configurations.SetVendorStateAsync(
        "Eversense", FollowedPerson.VendorStateKey, JsonSerializer.SerializeToNode(new FollowedPerson(Ann, other))!, default);

    private async Task<FollowedPerson?> KeptAsync() => FollowedPerson.FromStored(
        await _configurations.GetVendorStateAsync("Eversense", FollowedPerson.VendorStateKey, default));

    [Fact]
    public async Task ThePersonTheAccountLists_ReplacesTheOneKept()
    {
        await KeepAsync(Bob);

        (await _service.AcceptOtherPersonAsync("eversense", "p2")).Should().BeTrue();

        (await KeptAsync()).Should().Be(new FollowedPerson(Bob, null));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnotherId_OrNoQuestion_ChangesNothing(bool asked)
    {
        await KeepAsync(asked ? Bob : null);

        (await _service.AcceptOtherPersonAsync("eversense", asked ? "p3" : "p2")).Should().BeFalse();

        (await KeptAsync()).Should().Be(new FollowedPerson(Ann, asked ? Bob : null));
    }
}
