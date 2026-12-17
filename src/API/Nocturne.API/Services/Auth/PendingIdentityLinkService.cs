using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using Nocturne.API.Multitenancy;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Services.Auth;

/// <summary>The identity a provider proved at a sign-in, with what it says about its address.</summary>
/// <param name="Subject">The identity's subject claim.</param>
/// <param name="Email">The address the provider asserted.</param>
/// <param name="EmailVerified">Whether the provider asserted the address as verified.</param>
/// <param name="HostedDomain">Google's <c>hd</c> claim (<see cref="OidcEmailTrust.VouchesFor"/>).</param>
/// <param name="AccountName">What the identity's account is called at the provider; null when it has no name.</param>
public sealed record ProvedIdentity(
    string Subject, string? Email, bool EmailVerified, string? HostedDomain = null, OidcAccountName? AccountName = null);

/// <summary>An identity offered to an existing account, and the token the browser holds for it.</summary>
/// <param name="Token">The protected token; it carries only the offer's id and expiry.</param>
/// <param name="SubjectId">The account the identity is offered to, for the audit row only.</param>
/// <param name="ExpiresAt">When the offer ends (UTC).</param>
public sealed record PendingIdentityLinkOffer(string Token, Guid SubjectId, DateTime ExpiresAt);

/// <summary>An offer still open to an answer, as the owner of the account it names is asked it.</summary>
/// <param name="Id">The offer, which an answer names so that it answers what was shown.</param>
/// <param name="SubjectId">The only account that may answer.</param>
/// <param name="ProviderName">The provider whose identity it is.</param>
/// <param name="AccountName">What the identity's account is called at the provider; null when it has no name.</param>
/// <param name="Email">The address the provider asserted.</param>
public sealed record OpenIdentityOffer(
    Guid Id, Guid SubjectId, string ProviderName, OidcAccountName? AccountName, string Email);

/// <summary>How adding an offered identity ended.</summary>
public enum IdentityOfferAnswer
{
    /// <summary>The account holds the identity.</summary>
    Added,

    /// <summary>The offer is not open to this caller: it ended, was answered, or is another account's.</summary>
    NotOpen,

    /// <summary>Another account took the identity after the offer was made.</summary>
    HeldByAnother,
}

/// <summary>
/// Offers a provider identity that no account holds to the existing account whose confirmed address
/// the provider asserted as verified. The account's owner, signed in the usual way, is asked whether
/// to add it, and only their answer does (<see cref="AddAsync"/>). A sign-in adds nothing: the
/// cookie that carries an offer says which browser holds it, not who put it there.
/// </summary>
/// <remarks>
/// An offer needs all of: a provider trusted for email matching
/// (<see cref="OidcProvider.TrustEmailForAccountMatching"/>), an address the provider asserted as
/// verified and vouches for (<see cref="OidcEmailTrust.VouchesFor"/>), and exactly one active account
/// of this server whose confirmed address it is, which on a tenant host must be a member of that
/// tenant. The offer is a row (<see cref="IPendingIdentityLinkRepository"/>) bound to the account, the
/// identity and the host, and the browser holds a protected token naming it in a host-only cookie.
/// Everything but the uniqueness of the address is read again at the answer. Adding deletes the row
/// first, so an offer adds at most one identity whatever happens next.
/// </remarks>
public class PendingIdentityLinkService
{
    /// <summary>How long an offer waits for its answer, the sign-in before it included.</summary>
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
    /// <param name="identity">The identity it proved.</param>
    /// <param name="tenantId">The tenant the sign-in runs on; null on a host that resolves none.</param>
    /// <param name="ct">Cancellation token.</param>
    public virtual async Task<PendingIdentityLinkOffer?> OfferAsync(
        OidcProvider provider, ProvedIdentity identity, Guid? tenantId, CancellationToken ct = default)
    {
        if (!MayMatchByEmail(provider) || !identity.EmailVerified
            || string.IsNullOrWhiteSpace(identity.Subject) || !EmailAddresses.IsBareAddress(identity.Email))
            return null;

        var address = identity.Email!.Trim();
        if (!OidcEmailTrust.VouchesFor(provider.IssuerUrl, address, identity.HostedDomain))
            return null;

        var now = _time.GetUtcNow().UtcDateTime;
        var matches = tenantId is { } tenant
            ? await _subjects.FindMembersByConfirmedEmailAsync(tenant, address, now, ct)
            : await _subjects.FindByConfirmedEmailAsync(address, ct);

        // Several accounts holding one address leave no single account to offer the identity to.
        if (matches is not [var match] || !HoldsAddress(match, address))
            return null;

        var expiresAt = now.Add(Lifetime);
        var id = await _links.CreateAsync(
            new PendingIdentityLink(
                match.Id, provider.Id, identity.Subject, provider.IssuerUrl, address, identity.AccountName,
                tenantId, now, expiresAt),
            ct);

        _logger.LogInformation(
            "Offered provider {ProviderId} identity to subject {SubjectId} by its confirmed address",
            provider.Id, match.Id);

        var token = _protector.Protect(JsonSerializer.Serialize(new TokenPayload(id, expiresAt)));
        return new PendingIdentityLinkOffer(token, match.Id, expiresAt);
    }

    /// <summary>
    /// The offer <paramref name="token"/> names, while it could still be added on this host; null
    /// when it has ended. It says nothing about who is asking: show the question only to
    /// <see cref="OpenIdentityOffer.SubjectId"/>.
    /// </summary>
    public virtual async Task<OpenIdentityOffer?> FindOpenAsync(string token, Guid? tenantId, CancellationToken ct) =>
        await ReadOpenAsync(token, tenantId, ct) is { } open
            ? new OpenIdentityOffer(open.Id, open.Link.SubjectId, open.Provider.Name, open.Link.AccountName, open.Link.Email)
            : null;

    /// <summary>
    /// Adds the offered identity to the account it was offered to, records
    /// <see cref="AuthAuditEventType.OidcIdentityLinked"/> and tells the account's address. A caller
    /// that is not that account, or names another offer than the one the token holds, changes nothing.
    /// </summary>
    /// <remarks>
    /// Takes no cancellation token: a caller that hangs up once the identity is stored must not stop
    /// the audit row and the notice that follow it.
    /// </remarks>
    /// <param name="token">The token from <see cref="OfferAsync"/>.</param>
    /// <param name="offerId">The offer the person was shown.</param>
    /// <param name="subjectId">The account whose own sign-in answers.</param>
    /// <param name="tenant">The tenant of the request's host; null on one that resolves none.</param>
    /// <param name="ipAddress">The request's address, for the audit row.</param>
    /// <param name="userAgent">The request's agent, for the audit row.</param>
    public virtual async Task<IdentityOfferAnswer> AddAsync(
        string token, Guid offerId, Guid subjectId, TenantContext? tenant, string? ipAddress, string? userAgent)
    {
        var open = await ReadOpenAsync(token, tenant?.TenantId, CancellationToken.None);
        if (open is null || !open.IsAnsweredBy(offerId, subjectId)
            || !await _links.DeleteAsync(open.Id, CancellationToken.None))
            return IdentityOfferAnswer.NotOpen;

        var (link, provider) = (open.Link, open.Provider);
        var (outcome, identityId) = await _subjectService.AttachOidcIdentityAsync(
            subjectId, provider.Id, link.OidcSubjectId, link.Issuer, link.Email, emailVerified: true, link.AccountName);
        if (outcome is OidcLinkOutcome.AlreadyLinkedToOther)
            return IdentityOfferAnswer.HeldByAnother;
        if (outcome is OidcLinkOutcome.AlreadyLinkedToSelf)
            return IdentityOfferAnswer.Added;

        await _audit.LogAsync(AuthAuditEventType.OidcIdentityLinked, subjectId, success: true,
            ipAddress: ipAddress, userAgent: userAgent,
            detailsJson: JsonSerializer.Serialize(new
            {
                identityId,
                providerId = provider.Id,
                method = "email_match",
            }));

        _logger.LogInformation(
            "OIDC identity {IdentityId} added to subject {SubjectId}, who was offered it by a confirmed-address match",
            identityId, subjectId);

        if (tenant is not null)
            _ = _notifier.NotifyAsync(tenant, open.Account.Email!, open.Account.Name, provider.Name);
        else
            _logger.LogInformation(
                "No notice of the identity added to subject {SubjectId}: it was added on a host with no site", subjectId);

        return IdentityOfferAnswer.Added;
    }

    /// <summary>Ends the offer without adding the identity. Takes the same caller <see cref="AddAsync"/> does.</summary>
    public virtual async Task<bool> DeclineAsync(string token, Guid offerId, Guid subjectId, Guid? tenantId)
    {
        var open = await ReadOpenAsync(token, tenantId, CancellationToken.None);
        return open is not null && open.IsAnsweredBy(offerId, subjectId)
            && await _links.DeleteAsync(open.Id, CancellationToken.None);
    }

    /// <summary>
    /// The offer with the account and the provider as they are now. The account may have left the
    /// address, and the provider may have been switched off, stopped being trusted or moved to another
    /// issuer, since it was made.
    /// </summary>
    private async Task<OpenLink?> ReadOpenAsync(string token, Guid? tenantId, CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        if (ReadToken(token, now) is not { } id
            || await _links.FindAsync(id, now, ct) is not { } link
            || link.BoundTenantId != tenantId)
            return null;

        if (await _providers.GetProviderByIdAsync(link.ProviderId)
                is not { IsEnabled: true } provider
            || !MayMatchByEmail(provider)
            || !string.Equals(provider.IssuerUrl, link.Issuer, StringComparison.Ordinal))
            return null;

        return await _subjects.GetAsync(link.SubjectId, ct) is { } account && HoldsAddress(account, link.Email)
            ? new OpenLink(id, link, provider, account)
            : null;
    }

    /// <summary>
    /// Whether the provider's verified addresses find accounts. Never for Nocturne Relay, whatever its
    /// row holds: it can keep the setting of the provider it took the row over from, and only the
    /// account page's own link checks that an owner has a passkey beside the relay
    /// (<see cref="RelayPasskeyStanding.LinkNeedsPasskey"/>).
    /// </summary>
    private static bool MayMatchByEmail(OidcProvider provider) =>
        provider is { TrustEmailForAccountMatching: true, IsNocturneRelay: false };

    private static bool HoldsAddress(SubjectRecord account, string address) =>
        account is { HoldsStanding: true, EmailConfirmedAt: not null } && EmailAddresses.AreSame(account.Email, address);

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

    private sealed record OpenLink(Guid Id, PendingIdentityLink Link, OidcProvider Provider, SubjectRecord Account)
    {
        public bool IsAnsweredBy(Guid offerId, Guid subjectId) => Id == offerId && Link.SubjectId == subjectId;
    }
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
