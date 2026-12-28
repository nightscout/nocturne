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
using Nocturne.Infrastructure.Shared.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Connectors;

/// <summary>
/// What the two readers of a stored secrets column do with a column that holds no map, a null value,
/// an entry that does not decrypt and a column that is not a map of strings.
/// </summary>
[Trait("Category", "Unit")]
public sealed class ConnectorConfigurationStoredSecretsTests : IDisposable
{
    private const string ConnectorName = "glooko";

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqlite();
    private readonly NocturneDbContext _dbContext;
    private readonly Guid _tenantId = Guid.CreateVersion7();
    private readonly SecretEncryptionService _encryption = new(
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["INSTANCE_KEY"] = "test-instance-key" }).Build(), NullLogger<SecretEncryptionService>.Instance);
    private readonly ConnectorConfigurationService _service;

    public ConnectorConfigurationStoredSecretsTests()
    {
        _dbContext = _db.CreateContext(_tenantId);
        _dbContext.Tenants.Add(new TenantEntity { Id = _tenantId, Slug = "tenant", DisplayName = "Tenant", IsActive = true });
        _dbContext.SaveChanges();

        _service = new ConnectorConfigurationService(
            new ConnectorConfigurationRepository(_dbContext.AsFactory(), time: TimeProvider.System),
            new SubjectRepository(_dbContext.AsFactory(), AccountLinkRoutes.Off, time: TimeProvider.System),
            new OAuthGrantRepository(_dbContext.AsFactory()),
            _encryption,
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
    }

    private async Task StoreAsync(string secretsJson)
    {
        await using var db = _db.CreateContext(_tenantId);
        db.ConnectorConfigurations.Add(new ConnectorConfigurationEntity
        {
            TenantId = _tenantId,
            Id = Guid.CreateVersion7(),
            ConnectorName = ConnectorName,
            SecretsJson = secretsJson,
        });
        await db.SaveChangesAsync();
    }

    private async Task<string[]> StoredSecretsAsync() =>
        (await _service.GetAllConnectorStatusAsync()).Single(s => s.ConnectorName == ConnectorName).StoredSecrets.ToArray();

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    public async Task A_column_holding_no_map_reads_as_no_secrets(string json)
    {
        await StoreAsync(json);

        (await _service.GetSecretsAsync(ConnectorName)).Should().BeEmpty();
        (await StoredSecretsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_null_value_is_not_a_stored_secret_and_an_entry_that_does_not_decrypt_reads_as_empty()
    {
        await StoreAsync(JsonSerializer.Serialize(new Dictionary<string, string?>
        {
            ["Password"] = _encryption.Encrypt("hunter2"),
            ["Username"] = null,
            ["Other"] = "not a ciphertext",
        }));

        (await _service.GetSecretsAsync(ConnectorName)).Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["Password"] = "hunter2",
            ["Username"] = "",
            ["Other"] = "",
        });
        (await StoredSecretsAsync()).Should().BeEquivalentTo(["Password", "Other"]);
    }

    [Fact]
    public async Task A_column_that_is_not_a_map_of_strings_throws_from_both_readers()
    {
        await StoreAsync("[1]");

        await ((Func<Task>)(() => _service.GetSecretsAsync(ConnectorName))).Should().ThrowAsync<JsonException>();
        await ((Func<Task>)StoredSecretsAsync).Should().ThrowAsync<JsonException>();
    }
}
