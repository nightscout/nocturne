using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.GlookoXt.Configurations;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.Connectors.GlookoXt.Services;

/// <summary>
///     Hands out the stored <see cref="GlookoXtConnectorConfiguration.AccessToken"/>. Nothing is acquired: Glooko XT
///     signs a patient in with a code it emails them, so only the person can replace a token that is missing or
///     expired.
/// </summary>
public class GlookoXtAuthTokenProvider(
    HttpClient httpClient,
    IConnectorTokenCache tokenCache,
    IConnectorServerResolver<GlookoXtConnectorConfiguration> serverResolver,
    ITenantAccessor tenantAccessor,
    ILogger<GlookoXtAuthTokenProvider> logger,
    IRetryDelayStrategy retryDelayStrategy,
    TimeProvider timeProvider)
    : AuthTokenProviderBase<GlookoXtConnectorConfiguration>(
        httpClient, tokenCache, serverResolver, tenantAccessor, logger, retryDelayStrategy)
{
    protected override Task<(string? Token, DateTime ExpiresAt, IReadOnlyDictionary<string, string>? Metadata)> AcquireTokenAsync(
        GlookoXtConnectorConfiguration config, CancellationToken cancellationToken)
    {
        var token = config.AccessToken?.Trim();
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var expiresAt = GlookoXtJwt.TryGetExpiry(token) ?? now + GlookoXtConstants.UnknownExpiryLifetime;
        if (!string.IsNullOrEmpty(token) && expiresAt > now)
            return Answer(token, expiresAt);

        RecordSignInRefused(ConnectorSyncReason.SignInReconnectRequired);
        return Answer(null, DateTime.MinValue);
    }

    private static Task<(string?, DateTime, IReadOnlyDictionary<string, string>?)> Answer(string? token, DateTime expiresAt) =>
        Task.FromResult<(string?, DateTime, IReadOnlyDictionary<string, string>?)>((token, expiresAt, null));
}
