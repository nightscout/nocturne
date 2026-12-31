using Nocturne.API.Tests.TestDoubles;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Services.Realtime;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Connectors;

public class ConnectorConfigurationHealthReasonTests : IDisposable
{
    private const string ConnectorName = "glooko";

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _dbContext;
    private readonly Guid _tenantId = Guid.CreateVersion7();
    private readonly ConnectorConfigurationService _service;

    public ConnectorConfigurationHealthReasonTests()
    {
        _db = TestDbContextFactory.CreateSqlite();
        _dbContext = _db.CreateContext(_tenantId);
        _dbContext.Tenants.Add(new TenantEntity
        {
            Id = _tenantId,
            Slug = "tenant",
            DisplayName = "Tenant",
            IsActive = true,
        });
        _dbContext.SaveChanges();

        _service = new ConnectorConfigurationService(
            new ConnectorConfigurationRepository(_dbContext.AsFactory(), time: TimeProvider.System),
            new SubjectRepository(_dbContext.AsFactory(), AccountLinkRoutes.Off, time: TimeProvider.System),
            new OAuthGrantRepository(_dbContext.AsFactory()),
            Mock.Of<ISecretEncryptionService>(),
            Mock.Of<ISignalRBroadcastService>(),
            new TestAuditActor(),
            Mock.Of<ITenantAccessor>(),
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

    private async Task Fail(ConnectorSyncReason reason, string message = "detail")
    {
        await _service.SaveConfigurationAsync(ConnectorName, JsonDocument.Parse("""{"enabled":true}"""));
        await _service.UpdateHealthStateAsync(
            ConnectorName, lastErrorMessage: message, lastErrorReason: reason,
            lastErrorAt: DateTime.UtcNow, isHealthy: false);
    }

    [Fact]
    public async Task AFailureStoresItsReasonBesideItsMessage()
    {
        await Fail(ConnectorSyncReason.SignInFailed);

        var state = await _service.GetHealthStateAsync(ConnectorName);

        state!.LastErrorReason.Should().Be(ConnectorSyncReason.SignInFailed);
        state.LastErrorMessage.Should().Be("detail");
    }

    [Fact]
    public async Task ASuccessThatClearsTheMessageClearsTheReason()
    {
        await Fail(ConnectorSyncReason.SignInFailed);

        await _service.UpdateHealthStateAsync(
            ConnectorName, lastErrorMessage: string.Empty, lastErrorAt: DateTime.MinValue, isHealthy: true);

        var state = await _service.GetHealthStateAsync(ConnectorName);
        state!.LastErrorMessage.Should().BeNull();
        state.LastErrorReason.Should().BeNull();
    }

    [Fact]
    public async Task AnExplicitReasonSurvivesAnEmptyMessage()
    {
        await Fail(ConnectorSyncReason.SignInFailed);

        await _service.UpdateHealthStateAsync(
            ConnectorName, lastErrorMessage: string.Empty, lastErrorReason: ConnectorSyncReason.TimedOut,
            lastErrorAt: DateTime.UtcNow, isHealthy: false);

        (await _service.GetHealthStateAsync(ConnectorName))!.LastErrorReason.Should().Be(ConnectorSyncReason.TimedOut);
    }

    [Fact]
    public async Task AHealthyWriteWithNeitherMessageNorReasonClearsBoth()
    {
        await Fail(ConnectorSyncReason.SignInFailed);

        await _service.UpdateHealthStateAsync(ConnectorName, lastSuccessfulSync: DateTime.UtcNow, isHealthy: true);

        var state = await _service.GetHealthStateAsync(ConnectorName);
        state!.LastErrorReason.Should().BeNull();
        state.LastErrorMessage.Should().BeNull();
    }

    [Fact]
    public async Task AnUnhealthyWriteWithNeitherMessageNorReasonKeepsBoth()
    {
        await Fail(ConnectorSyncReason.SignInFailed);

        await _service.UpdateHealthStateAsync(ConnectorName, lastSyncAttempt: DateTime.UtcNow, isHealthy: false);

        var state = await _service.GetHealthStateAsync(ConnectorName);
        state!.LastErrorReason.Should().Be(ConnectorSyncReason.SignInFailed);
        state.LastErrorMessage.Should().Be("detail");
    }
}
