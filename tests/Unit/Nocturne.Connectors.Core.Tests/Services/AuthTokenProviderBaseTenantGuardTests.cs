using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.V4;
using Xunit;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Connectors.Core.Tests.Services;

/// <summary>
///     Regression tests: calling GetValidTokenAsync without a resolved tenant
///     must throw InvalidOperationException, not silently use Guid.Empty as the
///     cache key (which would leak tokens across tenants).
/// </summary>
public class AuthTokenProviderBaseTenantGuardTests
{
    private static readonly ConnectorServerResolver<TestConnectorConfig> NoOpResolver = new(null, null, null);

    [Fact]
    public async Task GetValidTokenAsync_Throws_WhenTenantNotResolved()
    {
        var tenantAccessor = new SettableTenantAccessor();

        using var httpClient = new HttpClient();
        var provider = new TestTokenProvider(
            httpClient,
            new ConnectorTokenCache(TimeProvider.System),
            NoOpResolver,
            tenantAccessor,
            NullLogger<TestTokenProvider>.Instance);

        var config = new TestConnectorConfig();

        var act = () => provider.GetValidTokenAsync(config, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*tenant*");
    }

    [Fact]
    public async Task GetValidTokenAsync_Succeeds_WhenTenantResolved()
    {
        var tenantAccessor = ResolvedTenant.Accessor();

        using var httpClient = new HttpClient();
        var provider = new TestTokenProvider(
            httpClient,
            new ConnectorTokenCache(TimeProvider.System),
            NoOpResolver,
            tenantAccessor,
            NullLogger<TestTokenProvider>.Instance);

        var config = new TestConnectorConfig();

        var token = await provider.GetValidTokenAsync(config, CancellationToken.None);

        token.Should().Be("test-token");
    }
}

public class TestConnectorConfig : BaseConnectorConfiguration
{
    public TestConnectorConfig() => ConnectSource = ConnectSource.Dexcom;

    [ConnectorProperty(ConnectorPropertyKey.Username)]
    public string Username { get; init; } = string.Empty;
}

file class TestTokenProvider(
    HttpClient httpClient,
    IConnectorTokenCache tokenCache,
    IConnectorServerResolver<TestConnectorConfig> serverResolver,
    ITenantAccessor tenantAccessor,
    ILogger logger)
    : AuthTokenProviderBase<TestConnectorConfig>(
        httpClient, tokenCache, serverResolver, tenantAccessor, logger, new RecordingRetryDelayStrategy())
{
    protected override string ConnectorName => "Test";

    protected override Task<(string? Token, DateTime ExpiresAt, IReadOnlyDictionary<string, string>? Metadata)> AcquireTokenAsync(
        TestConnectorConfig config, CancellationToken cancellationToken)
    {
        return Task.FromResult<(string?, DateTime, IReadOnlyDictionary<string, string>?)>(
            ("test-token", DateTime.UtcNow.AddHours(1), null));
    }
}
