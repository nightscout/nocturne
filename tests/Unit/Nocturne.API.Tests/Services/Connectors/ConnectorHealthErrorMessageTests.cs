using Nocturne.API.Tests.TestDoubles;
using System.Text;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Services.Realtime;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.API.Tests.Services.Connectors;

/// <summary>
/// The health-state write fits the joined sync errors to the column; see
/// <see cref="ConnectorConfigurationEntity.LastErrorMessageMaxLength"/>.
/// </summary>
public class ConnectorHealthErrorMessageTests : IDisposable
{
    private const string ConnectorName = "Glooko";
    private const string TruncationMarker = "... (truncated)";

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _dbContext;
    private readonly List<ConnectorConfigurationEntity> _saved = [];
    private readonly Guid _tenantId = Guid.CreateVersion7();
    private readonly ConnectorConfigurationService _service;

    public ConnectorHealthErrorMessageTests()
    {
        _db = TestDbContextFactory.CreateSqlite();

        _dbContext = _db.CreateContext(_tenantId);

        _dbContext.Tenants.Add(new TenantEntity
        {
            Id = _tenantId,
            Slug = "test",
            DisplayName = "Test",
            IsActive = true,
        });
        _dbContext.ConnectorConfigurations.Add(new ConnectorConfigurationEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            ConnectorName = ConnectorName,
            IsHealthy = true,
        });
        _dbContext.SaveChanges();

        var encryptionService = new Mock<ISecretEncryptionService>();
        encryptionService.Setup(e => e.IsConfigured).Returns(true);

        var contexts = new TestNocturneDbContextFactory(_dbContext)
        {
            Prepare = c => c.SavingChanges += (_, _) => _saved.AddRange(c.ConnectorConfigurations.Local),
        };
        _service = new ConnectorConfigurationService(
            new ConnectorConfigurationRepository(contexts, time: TimeProvider.System),
            new SubjectRepository(contexts, AccountLinkRoutes.Off, time: TimeProvider.System),
            new OAuthGrantRepository(contexts),
            encryptionService.Object,
            Mock.Of<ISignalRBroadcastService>(),
            new TestAuditActor(),
            Mock.Of<ITenantAccessor>(),
            new ConfigurationBuilder().Build(),
            FixedOnlySite.Yes,
            NoPrivateOrigins.Instance,
            Mock.Of<IHostEnvironment>(),
            Enumerable.Empty<IConnectorCacheInvalidator>(),
            TimeProvider.System,
            NullLogger<ConnectorConfigurationService>.Instance);
    }

    public void Dispose()
    {
        _dbContext.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task UpdateHealthStateAsync_WithAnOverlongErrorMessage_StoresItTruncatedAndMarked()
    {
        // Enough distinct chunk errors that de-duplication cannot bring the join under the column.
        var errors = Enumerable.Range(1, 40)
            .Select(i => $"Chunk {i}/40 failed (2026-01-{i % 28 + 1:00} to 2026-02-{i % 28 + 1:00})");
        var joined = string.Join("; ", errors);
        joined.Length.Should().BeGreaterThan(ConnectorConfigurationEntity.LastErrorMessageMaxLength);

        await _service.UpdateHealthStateAsync(ConnectorName, lastErrorMessage: joined, isHealthy: false);

        var stored = (await _service.GetHealthStateAsync(ConnectorName))!.LastErrorMessage!;
        stored.Length.Should().Be(ConnectorConfigurationEntity.LastErrorMessageMaxLength);
        stored.Should().EndWith(TruncationMarker);
        stored.Should().StartWith(joined[..100]);
    }

    /// <summary>
    /// A cut that lands between a surrogate pair leaves a lone surrogate, which the driver's strict
    /// UTF-8 encoder rejects — the same failed write the truncation exists to prevent.
    /// </summary>
    [Fact]
    public async Task UpdateHealthStateAsync_WhenTheCutLandsInsideASurrogatePair_StoresEncodableText()
    {
        // The cut keeps 985 chars less the marker, so the pair's high surrogate lands on the boundary.
        var message = new string('a', 984) + "😀" + new string('b', 100);
        message.Length.Should().BeGreaterThan(ConnectorConfigurationEntity.LastErrorMessageMaxLength);

        await _service.UpdateHealthStateAsync(ConnectorName, lastErrorMessage: message, isHealthy: false);

        // The entity the service's context saved, not a re-read: SQLite substitutes a replacement
        // character on the way out, which would hide the lone surrogate the driver has to encode.
        var stored = _saved.Last().LastErrorMessage!;
        stored.Length.Should().BeLessThanOrEqualTo(ConnectorConfigurationEntity.LastErrorMessageMaxLength);
        stored.Should().EndWith(TruncationMarker);
        stored.Should().NotContainAny("\uD83D", "\uDE00");

        var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        var encode = () => strictUtf8.GetBytes(stored);
        encode.Should().NotThrow<EncoderFallbackException>("a lone surrogate cannot be encoded for the write");
    }

    [Fact]
    public async Task UpdateHealthStateAsync_WithAMessageThatFits_StoresItUnchanged()
    {
        const string message = "StateSpans publish failed";

        await _service.UpdateHealthStateAsync(ConnectorName, lastErrorMessage: message, isHealthy: false);

        var stored = (await _service.GetHealthStateAsync(ConnectorName))!.LastErrorMessage;
        stored.Should().Be(message);
    }

    [Fact]
    public async Task UpdateHealthStateAsync_AtExactlyTheColumnLength_StoresItUnchanged()
    {
        var message = new string('x', ConnectorConfigurationEntity.LastErrorMessageMaxLength);

        await _service.UpdateHealthStateAsync(ConnectorName, lastErrorMessage: message, isHealthy: false);

        var stored = (await _service.GetHealthStateAsync(ConnectorName))!.LastErrorMessage;
        stored.Should().Be(message);
    }
}
