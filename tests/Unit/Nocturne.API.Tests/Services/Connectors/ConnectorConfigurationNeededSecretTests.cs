using Nocturne.API.Tests.TestDoubles;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Services.Realtime;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Connectors;

/// <summary>
/// The form says a property needs a secret from what the backend serves: the schema names the secret,
/// and the status names the secrets that hold a value.
/// </summary>
public class ConnectorConfigurationNeededSecretTests : IDisposable
{
    private const string ConnectorName = "glooko";

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _dbContext;
    private readonly Guid _tenantId = Guid.CreateVersion7();
    private readonly ConnectorConfigurationService _service;

    public ConnectorConfigurationNeededSecretTests()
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
            Encryption(),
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

    private static ISecretEncryptionService Encryption()
    {
        var encryption = new Mock<ISecretEncryptionService>();
        encryption.SetupGet(e => e.IsConfigured).Returns(true);
        encryption
            .Setup(e => e.EncryptSecrets(It.IsAny<Dictionary<string, string>>()))
            .Returns((Dictionary<string, string> secrets) => secrets);
        return encryption.Object;
    }

    public void Dispose()
    {
        _dbContext.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task TheNightscoutSchema_NamesTheSecretWriteBackNeeds()
    {
        using var schema = await _service.GetSchemaAsync("nightscout");

        schema.RootElement.GetProperty("properties").GetProperty("writeBackEnabled")
            .GetProperty("x-needsSecret").GetString().Should().Be("apiSecret");
        schema.RootElement.GetProperty("properties").GetProperty("url")
            .TryGetProperty("x-needsSecret", out _).Should().BeFalse();
    }

    [Fact]
    public async Task TheNightscoutSchema_SaysThatWriteBackSendsRecords()
    {
        using var schema = await _service.GetSchemaAsync("nightscout");

        schema.RootElement.GetProperty("properties").EnumerateObject()
            .Where(property => property.Value.TryGetProperty("x-sendsRecords", out _)).Select(property => property.Name)
            .Should().Equal("writeBackEnabled");
    }

    [Fact]
    public async Task TheLibreLinkUpSchema_OffersTheListOfPeopleOnThePatientId()
    {
        using var schema = await _service.GetSchemaAsync("librelinkup");

        var properties = schema.RootElement.GetProperty("properties");
        properties.GetProperty("patientId").GetProperty("x-listsPeople").GetBoolean().Should().BeTrue();
        properties.GetProperty("username").TryGetProperty("x-listsPeople", out _).Should().BeFalse();
        properties.EnumerateObject()
            .Where(p => p.Value.TryGetProperty("x-signsIn", out var signsIn) && signsIn.GetBoolean())
            .Select(p => p.Name)
            .Should().BeEquivalentTo("username", "password", "region");
    }

    [Fact]
    public async Task TheStatus_NamesOnlyTheSecretsThatHoldAValue()
    {
        await _service.SetActiveAsync(ConnectorName, isActive: true);
        await _service.SaveRuntimeSecretsAsync(
            ConnectorName,
            new Dictionary<string, string>(),
            new Dictionary<string, string> { ["Password"] = "stored", ["Username"] = "" });

        var status = (await _service.GetAllConnectorStatusAsync()).Single(s => s.ConnectorName == ConnectorName);

        status.StoredSecrets.Should().Equal("Password");
    }
}
