using Nocturne.API.Authorization;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Auth.RefusedKeys;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.API.Extensions;

namespace Nocturne.API.Middleware.Handlers;

/// <summary>
/// Authentication handler for API keys sent via the api-secret header or ?secret= query parameter.
/// Resolves both noc_-prefixed tokens (SHA-256 lookup against TokenHash) and legacy Nightscout
/// secrets (SHA-1 lookup against LegacySecretHash) through DirectGrant rows.
/// Returns the grant's actual scopes rather than hardcoded admin permissions.
/// </summary>
public class ApiKeyHandler : IAuthHandler
{
    public int Priority => 400;

    public string Name => "ApiKeyHandler";

    private readonly IOAuthGrantRepository _grants;
    private readonly TimeProvider _timeProvider;
    private readonly LastUsedClaims _lastUsedClaims;
    private readonly ILogger<ApiKeyHandler> _logger;

    /// <param name="grants">The stored grants, pinned per read to the request's tenant.</param>
    /// <param name="timeProvider">The clock a grant's liveness is checked against.</param>
    /// <param name="lastUsedClaims">Decides which concurrent request stamps the grant.</param>
    /// <param name="logger">Logs lookup outcomes and a failed last-used stamp or rotation nudge.</param>
    public ApiKeyHandler(
        IOAuthGrantRepository grants,
        TimeProvider timeProvider,
        LastUsedClaims lastUsedClaims,
        ILogger<ApiKeyHandler> logger)
    {
        _grants = grants;
        _timeProvider = timeProvider;
        _lastUsedClaims = lastUsedClaims;
        _logger = logger;
    }

    public async Task<AuthResult> AuthenticateAsync(HttpContext context)
    {
        // 1. Extract value from the api-secret header or ?secret= query param.
        var apiKey = ReadSecret(context.Request);

        // 2. If null/empty -> Skip
        if (string.IsNullOrEmpty(apiKey))
            return AuthResult.Skip();

        // 3. Resolve tenant context
        if (context.GetTenantContext() is not { } tenantCtx)
        {
            _logger.LogWarning("API key provided but no tenant context resolved");
            return AuthResult.Failure("API key requires a resolved tenant");
        }

        // 4. Determine how the secret is matched
        var lookup = DirectGrantLookups.OfApiSecret(apiKey);

        // 5. Query for matching grant
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var found = await _grants.FindLiveDirectGrantAsync(tenantCtx.TenantId, lookup, now, CancellationToken.None);

        if (found == null)
        {
            context.PresentKey(PresentedKey.Unmatched([lookup]));
            _logger.LogDebug("No matching API key grant found");
            return AuthResult.Failure("Invalid API key");
        }

        var grant = found.Grant;
        context.PresentKey(PresentedKey.Of(grant.Id));
        new RequestMembership(grant.SubjectId, tenantCtx.TenantId, MembershipFacts.From(found.Membership)).StoreOn(context);

        // 6. Fire-and-forget last-used stamp
        if (_lastUsedClaims.TryClaim(grant.Id, grant.LastUsedAt))
        {
            _ = DirectGrantTokenHandler.RecordLastUsedAsync(
                _grants, _logger, grant.Id, tenantCtx.TenantId,
                context.GetClientAddress(),
                context.Request.Headers.UserAgent.FirstOrDefault());
        }

        // 7. If this is a migrated full-access secret's first use, nudge rotation to scoped keys.
        //    Minted noc_ tokens also carry a LegacySecretHash (for pre-hashing clients), so the
        //    nudge keys off IsMigrated rather than the hash's presence.
        if (grant.IsMigrated && grant.LastUsedAt == null)
        {
            var scopeFactory = context.RequestServices?.GetService<IServiceScopeFactory>();
            if (scopeFactory != null)
            {
                _ = SendRotationNudgeAsync(scopeFactory, tenantCtx, grant);
            }
        }

        _logger.LogDebug("API key authentication successful for grant {GrantId}, subject {SubjectId}",
            grant.Id, grant.SubjectId);

        return AuthResult.Success(new AuthContext
        {
            IsAuthenticated = true,
            AuthType = AuthType.ApiKey,
            SubjectId = grant.SubjectId,
            Scopes = [.. grant.Scopes],
            LimitTo24Hours = grant.LimitTo24Hours,
            TokenId = grant.Id,
            CredentialFingerprint = AuditFingerprint.Of(
                AuditFingerprint.ApiSecretDomain, grant.TokenHash ?? grant.LegacySecretHash),
        });
    }

    /// <summary>
    /// The SHA-1 of the API secret the request presents, in lower-case hex, or null when it presents none.
    /// It says nothing about whether the secret authenticated the request.
    /// </summary>
    internal static string? ReadSecretHash(HttpRequest request) =>
        ReadSecret(request) is { Length: > 0 } secret ? HashOf(secret) : null;

    /// <summary>The API secret the request presents, in a header or in <c>?secret=</c>. Null or empty when it presents none.</summary>
    /// <remarks>
    /// Accepts the api_secret (underscore) spelling too: some legacy Nightscout clients send it, and
    /// the V1 OpenAPI docs advertise it as accepted.
    /// </remarks>
    internal static string? ReadSecret(HttpRequest request)
    {
        var secret = request.Headers["api-secret"].FirstOrDefault();
        if (string.IsNullOrEmpty(secret))
        {
            secret = request.Headers["api_secret"].FirstOrDefault();
        }

        return string.IsNullOrEmpty(secret) ? request.Query["secret"].FirstOrDefault() : secret;
    }

    /// <summary>Whether the request has a place <see cref="ReadSecret"/> reads, also with nothing in it.</summary>
    internal static bool NamesSecret(HttpRequest request) =>
        request.Headers.ContainsKey("api-secret") || request.Headers.ContainsKey("api_secret") || request.Query.ContainsKey("secret");

    /// <summary>Whether the secret is a <c>noc_</c> token, and not the SHA-1 a Nightscout client sends.</summary>
    internal static bool IsPlaintext(string secret) =>
        secret.StartsWith(DirectGrantTokenHandler.TokenPrefix, StringComparison.Ordinal);

    /// <remarks>
    /// Some clients (Android ones, for example) send uppercase hex, which the case-sensitive column
    /// comparison would miss: <see cref="HashUtils.Sha1Hex"/> stores lowercase.
    /// </remarks>
    internal static string HashOf(string secret) =>
        IsPlaintext(secret) ? HashUtils.Sha1Hex(secret) : secret.ToLowerInvariant();

    /// <remarks>
    /// Runs after the request may have ended, on a scope of its own opened on the grant's tenant: the
    /// notification is tenant-scoped, and a fresh scope carries no tenant until one is set. A site
    /// secret held by the device subject has no person behind it to read the nudge, so it goes to
    /// the tenant's owner.
    /// </remarks>
    private async Task SendRotationNudgeAsync(
        IServiceScopeFactory scopeFactory, TenantContext tenant, DirectGrantCredential grant)
    {
        try
        {
            await using var scope = TenantJobScope.Open(scopeFactory, tenant, "api-key-handler");
            var notificationService = scope.ServiceProvider.GetRequiredService<IInAppNotificationService>();

            string? recipient = grant.SubjectId.ToString();
            if (await scope.ServiceProvider.GetRequiredService<ISubjectRepository>()
                    .FindDeviceSubjectAsync(CancellationToken.None) == grant.SubjectId)
            {
                recipient = await scope.ServiceProvider.GetRequiredService<ITenantOwnerResolver>()
                    .GetOwnerSubjectIdAsync(tenant.TenantId);
            }

            if (recipient is null)
            {
                return;
            }

            await notificationService.CreateNotificationAsync(
                userId: recipient,
                type: InAppNotificationType.ApiKeyRotation,
                title: NotificationLabel.RotateApiKey.ToWireString(),
                category: NotificationCategory.ActionRequired,
                urgency: NotificationUrgency.Info,
                icon: "key",
                source: "api-key-handler",
                subtitle: NotificationLabel.RotateApiKeySubtitle.ToWireString(),
                sourceId: grant.Id.ToString(),
                actions:
                [
                    new NotificationActionDto
                    {
                        ActionId = NotificationActionId.ManageKeys.ToWireString(),
                        Label = NotificationLabel.ManageKeys.ToWireString(),
                    },
                ]);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to send rotation nudge notification for grant {GrantId}", grant.Id);
        }
    }

}
