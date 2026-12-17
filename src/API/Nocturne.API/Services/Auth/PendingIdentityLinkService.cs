using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using Nocturne.API.Multitenancy;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Services.Auth;

/// <summary>An identity offered to an existing account, and the token the browser holds for it.</summary>
/// <param name="Token">The protected token; it carries only the offer's id and expiry.</param>
/// <param name="SubjectId">The account the identity is offered to, for the audit row only.</param>
/// <param name="ExpiresAt">When the offer stops being redeemable (UTC).</param>
public sealed record PendingIdentityLinkOffer(string Token, Guid SubjectId, DateTime ExpiresAt);

/// <summary>How redeeming a pending identity link ended.</summary>
public enum PendingIdentityLinkOutcome
{
    /// <summary>The identity was added to the account that signed in.</summary>
    Linked,

    /// <summary>The account that signed in already held the identity.</summary>
    AlreadyLinked,

    /// <summary>
    /// Nothing was added: the token was not readable, the offer was spent or expired, another
    /// account signed in, the provider no longer qualifies, or another account took the identity.
    /// </summary>
    NotLinked,
}

/// <summary>The outcome of a redemption, and the provider whose identity was added.</summary>
public sealed record PendingIdentityLinkRedemption(PendingIdentityLinkOutcome Outcome, OidcProvider? Provider = null)
{
    public static readonly PendingIdentityLinkRedemption NotLinked = new(PendingIdentityLinkOutcome.NotLinked);
}

/// <summary>
/// Offers a provider identity that no account holds to the existing account whose confirmed address
/// the provider asserted as verified, and adds it once that account's owner signs in the usual way.
/// Nothing is linked on the strength of the email alone.
/// </summary>
/// <remarks>
/// An offer needs all of: a provider trusted for email matching
/// (<see cref="OidcProvider.TrustEmailForAccountMatching"/>), an address the provider asserted as
/// verified, and exactly one active account of this server whose confirmed address it is, which on a
/// tenant host must be a member of that tenant. The offer is a row (<see cref="IPendingIdentityLinkRepository"/>)
/// bound to the account, the identity and the host, and the browser holds a protected token naming
/// it in a host-only cookie. Redemption deletes the row first, so a token adds at most one identity
/// whatever happens next, and adds it only to the account the offer named, after a sign-in that
/// passed every factor that account requires.
/// </remarks>
public class PendingIdentityLinkService
{
    /// <summary>How long an offer waits for the sign-in that completes it.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);

    private readonly IPendingIdentityLinkRepository _links;
    private readonly ISubjectRepository _subjects;
    private readonly ISubjectService _subjectService;
    private readonly IOidcProviderService _providers;
    private readonly IAuthAuditService _audit;
    private readonly SignInMethodAddedNotifier _notifier;
    private readonly IDataProtector _protector;
    private readonly TimeProvider _time;
    private readonly ILogger<PendingIdentityLinkService> _logger;

    public PendingIdentityLinkService(
        IPendingIdentityLinkRepository links,
        ISubjectRepository subjects,
        ISubjectService subjectService,
        IOidcProviderService providers,
        IAuthAuditService audit,
        SignInMethodAddedNotifier notifier,
        IDataProtectionProvider dataProtectionProvider,
        TimeProvider time,
        ILogger<PendingIdentityLinkService> logger)
    {
        _links = links;
        _subjects = subjects;
        _subjectService = subjectService;
        _providers = providers;
        _audit = audit;
        _notifier = notifier;
        _protector = dataProtectionProvider.CreateProtector("Nocturne.Oidc.PendingIdentityLink");
        _time = time;
        _logger = logger;
    }

    /// <summary>
    /// Offers the identity to the one account it matches, or answers null when the rules in the
    /// remarks of <see cref="PendingIdentityLinkService"/> do not all hold. A null tells the caller
    /// nothing it may show: the person is refused exactly as when no account has the address.
    /// </summary>
    /// <param name="provider">The provider that proved the identity.</param>
    /// <param name="oidcSubjectId">The identity's subject claim.</param>
    /// <param name="email">The address the provider asserted.</param>
    /// <param name="emailVerified">Whether the provider asserted the address as verified.</param>
    /// <param name="tenantId">The tenant the sign-in runs on; null on a host that resolves none.</param>
    /// <param name="ct">Cancellation token.</param>
    public virtual async Task<PendingIdentityLinkOffer?> OfferAsync(
        OidcProvider provider,
        string oidcSubjectId,
        string? email,
        bool? emailVerified,
        Guid? tenantId,
        CancellationToken ct = default)
    {
        if (!provider.TrustEmailForAccountMatching || emailVerified != true
            || string.IsNullOrWhiteSpace(oidcSubjectId) || !EmailAddresses.IsBareAddress(email))
            return null;

        var address = email!.Trim();
        var now = _time.GetUtcNow().UtcDateTime;
        var matches = tenantId is { } tenant
            ? await _subjects.FindMembersByConfirmedEmailAsync(tenant, address, now, ct)
            : await _subjects.FindByConfirmedEmailAsync(address, ct);

        // Several accounts holding one address leave no single account to offer the identity to.
        if (matches is not [{ HoldsStanding: true, EmailConfirmedAt: not null } match])
            return null;

        var expiresAt = now.Add(Lifetime);
        var id = await _links.CreateAsync(
            new PendingIdentityLink(
                match.Id, provider.Id, oidcSubjectId, provider.IssuerUrl, address, tenantId, now, expiresAt),
            ct);

        _logger.LogInformation(
            "Offered provider {ProviderId} identity to subject {SubjectId} by its confirmed address",
            provider.Id, match.Id);

        var token = _protector.Protect(JsonSerializer.Serialize(new TokenPayload(id, expiresAt)));
        return new PendingIdentityLinkOffer(token, match.Id, expiresAt);
    }

    /// <summary>
    /// Spends the offer <paramref name="token"/> names and, when it was made to
    /// <paramref name="signedInSubjectId"/> on this host, adds the identity to that account, records
    /// <see cref="AuthAuditEventType.OidcIdentityLinked"/> and tells the account's address. Called
    /// only once a sign-in has issued that account a session.
    /// </summary>
    /// <param name="token">The token from <see cref="OfferAsync"/>.</param>
    /// <param name="signedInSubjectId">The account the sign-in issued a session to.</param>
    /// <param name="tenant">The tenant of the host the sign-in ran on; null on one that resolves none.</param>
    /// <param name="ipAddress">The request's address, for the audit row.</param>
    /// <param name="userAgent">The request's agent, for the audit row.</param>
    /// <param name="ct">Cancellation token.</param>
    public virtual async Task<PendingIdentityLinkRedemption> RedeemAsync(
        string token,
        Guid signedInSubjectId,
        TenantContext? tenant,
        string? ipAddress,
        string? userAgent,
        CancellationToken ct = default)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        if (ReadToken(token, now) is not { } id)
            return PendingIdentityLinkRedemption.NotLinked;

        if (await _links.ConsumeAsync(id, now, ct) is not { } link)
            return PendingIdentityLinkRedemption.NotLinked;

        if (link.SubjectId != signedInSubjectId || link.BoundTenantId != tenant?.TenantId)
        {
            _logger.LogWarning(
                "Dropped the identity offered to subject {OfferedSubjectId}: subject {SignedInSubjectId} signed in on tenant {TenantId}",
                link.SubjectId, signedInSubjectId, tenant?.TenantId);
            return PendingIdentityLinkRedemption.NotLinked;
        }

        // Read again: the provider may have been switched off, or stopped being trusted, meanwhile.
        if (await _providers.GetProviderByIdAsync(link.ProviderId) is not { IsEnabled: true, TrustEmailForAccountMatching: true } provider
            || !string.Equals(provider.IssuerUrl, link.Issuer, StringComparison.Ordinal))
            return PendingIdentityLinkRedemption.NotLinked;

        var (outcome, identityId) = await _subjectService.AttachOidcIdentityAsync(
            signedInSubjectId, provider.Id, link.OidcSubjectId, link.Issuer, link.Email, emailVerified: true);

        switch (outcome)
        {
            case OidcLinkOutcome.Created:
                break;
            case OidcLinkOutcome.AlreadyLinkedToSelf:
                return new PendingIdentityLinkRedemption(PendingIdentityLinkOutcome.AlreadyLinked, provider);
            default:
                return PendingIdentityLinkRedemption.NotLinked;
        }

        await _audit.LogAsync(AuthAuditEventType.OidcIdentityLinked, signedInSubjectId, success: true,
            ipAddress: ipAddress, userAgent: userAgent,
            detailsJson: JsonSerializer.Serialize(new
            {
                identityId,
                providerId = provider.Id,
                method = "email_match",
            }));

        _logger.LogInformation(
            "OIDC identity {IdentityId} added to subject {SubjectId} after a confirmed-address match",
            identityId, signedInSubjectId);

        await NotifyAsync(signedInSubjectId, tenant, provider, ct);
        return new PendingIdentityLinkRedemption(PendingIdentityLinkOutcome.Linked, provider);
    }

    private async Task NotifyAsync(Guid subjectId, TenantContext? tenant, OidcProvider provider, CancellationToken ct)
    {
        if (tenant is null)
        {
            _logger.LogInformation(
                "No notice of the identity added to subject {SubjectId}: the sign-in ran on a host with no site",
                subjectId);
            return;
        }

        if (await _subjects.GetAsync(subjectId, ct) is { Email: { } email, EmailConfirmedAt: not null } subject)
            _ = _notifier.NotifyAsync(tenant, email, subject.Name, provider.Name);
    }

    /// <summary>The offer id a token names, or null for a token this instance did not mint or that has expired.</summary>
    private Guid? ReadToken(string token, DateTime now)
    {
        try
        {
            var payload = JsonSerializer.Deserialize<TokenPayload>(_protector.Unprotect(token));
            return payload is { Id: var id, ExpiresAt: var expiresAt } && id != Guid.Empty && expiresAt > now ? id : null;
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException)
        {
            _logger.LogWarning("Ignored a pending identity link token that could not be read: {Error}", ex.GetType().Name);
            return null;
        }
    }

    private sealed record TokenPayload(Guid Id, DateTime ExpiresAt);
}

/// <summary>
/// Tells an account's confirmed address that an identity provider was added as a way to sign in, by
/// <see cref="IAccountLinkDelivery"/> (<see cref="AccountLinkKind.SignInMethodAdded"/>).
/// </summary>
public class SignInMethodAddedNotifier(
    IAccountLinkDelivery delivery,
    IOptions<BaseDomainOptions> baseDomain,
    ILogger<SignInMethodAddedNotifier> logger)
{
    /// <summary>The web page that lists the account's sign-in methods.</summary>
    public const string AccountPath = "/settings/account";

    /// <summary>
    /// Starts the delivery and returns without waiting on it, so a slow route does not hold up the
    /// sign-in. The returned task completes when delivery ends and never faults; only a test awaits it.
    /// </summary>
    public virtual Task NotifyAsync(TenantContext tenant, string email, string accountName, string providerName)
    {
        if (!delivery.IsConfigured || baseDomain.Value.TenantOrigin(tenant.Slug) is not { } origin)
            return Task.CompletedTask;

        var message = new AccountLinkMessage(
            AccountLinkKind.SignInMethodAdded,
            email,
            $"{origin}{AccountPath}",
            ExpiresAt: null,
            tenant.Slug,
            tenant.DisplayName,
            accountName,
            providerName);

        return Task.Run(async () =>
        {
            if (!await delivery.DeliverAsync(message, CancellationToken.None))
                logger.LogWarning("The notice of a sign-in method added on site {Slug} was not delivered", tenant.Slug);
        });
    }
}
