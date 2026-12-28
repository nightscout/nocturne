using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.V4.DevOnly;
using Nocturne.API.Models.DevOnly;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Shared.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.DevOnly;

/// <summary>
/// What the snapshot export does with a connector's stored secrets column: a column holding no map,
/// a null value, an entry that does not decrypt and a column that is not a map of strings.
/// </summary>
[Trait("Category", "Unit")]
public sealed class DevAdminSnapshotSecretsTests : IDisposable
{
    private readonly SqliteTestDatabase _database = TestDbContextFactory.CreateSqlite();
    private readonly Guid _tenantId = Guid.CreateVersion7();
    private readonly SecretEncryptionService _encryption = new(
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["INSTANCE_KEY"] = "test-instance-key" }).Build(), NullLogger<SecretEncryptionService>.Instance);
    private readonly Mock<ILogger<DevAdminController>> _logger = new();

    public void Dispose() => _database.Dispose();

    private async Task<Dictionary<string, string>?> ExportedSecretsAsync(string secretsJson)
    {
        await using (var seed = _database.CreateContext())
        {
            seed.Tenants.Add(new TenantEntity { Id = _tenantId, Slug = "t", DisplayName = "T", IsActive = true });
            seed.ConnectorConfigurations.Add(new ConnectorConfigurationEntity
            {
                TenantId = _tenantId,
                Id = Guid.CreateVersion7(),
                ConnectorName = "glooko",
                SecretsJson = secretsJson,
            });
            await seed.SaveChangesAsync();
        }

        await using var context = _database.CreateContext();
        var result = await NewController(context).ExportSnapshot(CancellationToken.None);

        var snapshot = result.Value ?? (DevSnapshotDto)((OkObjectResult)result.Result!).Value!;
        return snapshot.Tenants.Single().ConnectorConfigurations.Single().SecretsPlaintext;
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    public async Task A_column_holding_no_map_exports_no_secrets_and_logs_nothing(string json)
    {
        (await ExportedSecretsAsync(json)).Should().BeNull();

        WarningsWith("connector config").Should().Be(0);
    }

    [Fact]
    public async Task A_null_value_and_an_entry_that_does_not_decrypt_export_as_empty()
    {
        var secrets = await ExportedSecretsAsync(JsonSerializer.Serialize(new Dictionary<string, string?>
        {
            ["Password"] = _encryption.Encrypt("hunter2"),
            ["Username"] = null,
            ["Other"] = "not a ciphertext",
        }));

        secrets.Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["Password"] = "hunter2",
            ["Username"] = "",
            ["Other"] = "",
        });
    }

    [Fact]
    public async Task A_column_that_is_not_a_map_of_strings_exports_no_secrets_and_logs_a_warning_with_the_exception()
    {
        (await ExportedSecretsAsync("[1]")).Should().BeNull();

        _logger.Verify(l => l.Log(
            LogLevel.Warning, It.IsAny<EventId>(),
            It.Is<It.IsAnyType>((state, _) => LoggedState.Text(state).Contains("connector config")),
            It.IsAny<JsonException>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
    }

    private int WarningsWith(string text) => _logger.Invocations.Count(i =>
        i.Method.Name == nameof(ILogger.Log) && Assert.IsType<LogLevel>(i.Arguments[0]) == LogLevel.Warning
        && LoggedState.Text(i.Arguments[2]).Contains(text));

    private DevAdminController NewController(NocturneDbContext context) =>
        new(
            context.AsFactory(),
            new TenantMembershipRepository(context.AsFactory(), AccountLinkRoutes.Off),
            new SubjectRepository(context.AsFactory(), AccountLinkRoutes.Off, time: TimeProvider.System),
            new PasskeyCredentialRepository(context.AsFactory()),
            _encryption,
            Mock.Of<ITenantService>(),
            new MemoryCache(new MemoryCacheOptions()),
            TimeProvider.System,
            [], _logger.Object);
}
