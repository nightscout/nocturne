using System.Security.Cryptography;
using Nocturne.API.Extensions;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Security;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Auth;

/// <summary>
/// Manages guest access links backed by grants with <c>grant_type = "guest"</c>. Codes are short
/// alphanumeric strings (ABC-DEFG format) hashed with SHA-256 before storage.
/// </summary>
public class GuestLinkService : IGuestLinkService
{
    private static readonly TimeSpan LinkLifetime = TimeSpan.FromHours(48);
    private const int MaxActiveLinks = 5;
    private const string CodeAlphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";
    private const int CodeLength = 7;

    /// <summary>
    /// What a guest link gets when its creator chooses nothing. It includes
    /// <see cref="Scope.AlertsRead"/> so a guest sees an alarm that is firing.
    /// </summary>
    private static readonly List<string> DefaultScopes =
        [Scope.HealthRead, Scope.TherapyRead, Scope.ReportsRead, Scope.AlertsRead];

    /// <summary>
    /// The guest vocabulary as categories to pick from: <see cref="Scope.AllowedGuestScopes"/> without
    /// the <see cref="Scope.HealthRead"/> alias, which is a shorthand for others in the list, and
    /// without <see cref="Scope.IdentityRead"/>, which no guest view reads.
    /// </summary>
    private static readonly IReadOnlyList<string> SelectableScopes = Scope.AllowedGuestScopes
        .Where(scope => scope is not Scope.HealthRead and not Scope.IdentityRead)
        .Order(StringComparer.Ordinal)
        .ToList();

    /// <summary>The categories <paramref name="creatorScopes"/> may put on a guest link.</summary>
    public static GuestLinkScopeOptions ScopeOptions(IReadOnlySet<string> creatorScopes)
    {
        var available = SelectableScopes.Where(scope => Scope.Satisfies(creatorScopes, scope)).ToList();
        var defaults = Scope.NormalizeGuest(DefaultScopes);

        return new GuestLinkScopeOptions(available, available.Where(defaults.Contains).ToList());
    }

    private readonly INocturneDbContextFactory _contexts;
    private readonly IOAuthGrantRepository _grants;
    private readonly ITenantMembershipRepository _members;
    private readonly GuestSessionCacheService _sessionCache;
    private readonly GrantRevocationService _grantRevocation;
    private readonly TimeProvider _time;
    private readonly ILogger<GuestLinkService> _logger;

    /// <param name="contexts">Opens the unit of work a create or a revoke runs on.</param>
    /// <param name="grants">The stored grants.</param>
    /// <param name="members">What the maker of a link may give now.</param>
    /// <param name="sessionCache">Evicts a dismissed link's cached guest session.</param>
    /// <param name="grantRevocation">Stages a revoke and evicts the revoked grant's sessions.</param>
    /// <param name="time">The clock every expiry and activation is judged against.</param>
    /// <param name="logger">Logs links created, activated, revoked and dismissed, and refused attempts on another subject's link.</param>
    public GuestLinkService(
        INocturneDbContextFactory contexts,
        IOAuthGrantRepository grants,
        ITenantMembershipRepository members,
        GuestSessionCacheService sessionCache,
        GrantRevocationService grantRevocation,
        TimeProvider time,
        ILogger<GuestLinkService> logger)
    {
        _contexts = contexts ?? throw new ArgumentNullException(nameof(contexts));
        _grants = grants ?? throw new ArgumentNullException(nameof(grants));
        _members = members ?? throw new ArgumentNullException(nameof(members));
        _sessionCache = sessionCache;
        _grantRevocation = grantRevocation;
        _time = time;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<GuestLinkCreationResult> CreateGuestLinkAsync(
        Guid dataOwnerSubjectId,
        CredentialMaker creator,
        string label,
        string baseUrl,
        IReadOnlySet<string> creatorScopes,
        CallerStanding? caller,
        IEnumerable<string>? scopes = null,
        bool limitTo24Hours = false,
        CancellationToken ct = default)
    {
        var requestedScopes = ResolveScopes(scopes, creatorScopes);

        var scopeList = Scope.ValidateGrantScopes(requestedScopes, OAuthGrantTypes.Guest);

        await using var unit = await DbUnitOfWork.OpenAsync(_contexts, ct);
        var grants = new OAuthGrantRepository(unit);
        var (grantId, code) = await unit.CommitAsync(
            async token =>
            {
                // The insert takes the same locks. They come first here, so the caller and the count are read under them.
                await MemberCreations.LockMakerAsync(unit, creator, token);
                await TenantMembershipRepository.RequireCallerAsync(unit, unit.Context.TenantId, caller, token);

                if (await grants.CountLiveGuestLinksAsync(dataOwnerSubjectId, Now(), token) >= MaxActiveLinks)
                {
                    throw new InputRefusedException(
                        $"Maximum of {MaxActiveLinks} active guest links reached for this data owner.");
                }

                var minted = GenerateCode();
                var id = await grants.CreateMadeAsync(
                    new NewOAuthGrant(
                        ClientEntityId: null,
                        dataOwnerSubjectId,
                        OAuthGrantTypes.Guest,
                        scopeList,
                        label,
                        TokenHash: CredentialHash.GuestCode(minted),
                        LegacySecretHash: null,
                        ExpiresAt: Now() + LinkLifetime,
                        limitTo24Hours),
                    creator,
                    token);
                await unit.Context.SaveChangesAsync(token);
                return (Id: id, Code: minted);
            },
            verifySucceeded: (made, token) => grants.LandedAsync(made.Id, token),
            ct: ct);
        var grant = await _grants.GetAsync(grantId, ct)
            ?? throw new InvalidOperationException($"Guest link {grantId} is not readable after its save.");

        var info = MapToInfo(grant);
        var formatted = FormatCode(code);
        var fullUrl = $"{baseUrl.TrimEnd('/')}/guest/{formatted}";

        _logger.LogInformation(
            "Guest link created for data owner {DataOwnerSubjectId} by {CreatedBySubjectId}, expires {ExpiresAt}",
            dataOwnerSubjectId, creator.SubjectId, grant.ExpiresAt);

        return new GuestLinkCreationResult(formatted, fullUrl, info);
    }

    /// <summary>
    /// The scopes to store on a new guest link. Explicit scopes are checked against the creator's
    /// own (see <see cref="Scope.ValidateDelegation"/>); with none, <see cref="DefaultScopes"/> are
    /// expanded, cut to the guest vocabulary, and narrowed to what the creator holds.
    /// </summary>
    private static IEnumerable<string> ResolveScopes(
        IEnumerable<string>? scopes, IReadOnlySet<string> creatorScopes)
    {
        if (scopes is not null && scopes.Any())
        {
            var violation = Scope.ValidateDelegation(scopes, creatorScopes);
            if (violation is not null)
                throw new GrantCeilingViolationException(violation);

            return scopes;
        }

        var narrowed = Scope.NormalizeGuest(DefaultScopes)
            .Where(scope => Scope.Satisfies(creatorScopes, scope))
            .ToHashSet(StringComparer.Ordinal);

        if (narrowed.Count == 0)
        {
            throw new GrantCeilingViolationException(new GrantCeilingViolation(
                GrantCeilingViolation.ExceedsGranter,
                "None of the default guest scopes are available to this account."));
        }

        return narrowed;
    }

    /// <inheritdoc />
    public async Task<GuestLinkActivationResult> ActivateAsync(
        string code,
        string? ipAddress,
        string? userAgent,
        CancellationToken ct = default)
    {
        var normalized = code.Replace("-", "").ToUpperInvariant();
        var hash = CredentialHash.GuestCode(normalized);
        var now = Now();

        // The maker is asked before the code is used, so it still works when they have the rights again.
        if (await _grants.FindRedeemableGuestAsync(hash, now, ct) is not { } grant
            || await SessionOfAsync(grant, now, ct) is not { } session
            || await _grants.ActivateGuestAsync(hash, now, new GrantPresentation(ipAddress, userAgent), ct) is null)
        {
            return new GuestLinkActivationResult(
                false, null,
                await _grants.IsGuestCodePausedAsync(hash, now, ct)
                    ? "This guest link does not work now. Try again later."
                    : "Invalid or expired code");
        }

        _logger.LogInformation("Guest link {GrantId} activated", grant.Id);

        return new GuestLinkActivationResult(true, session, null);
    }

    /// <inheritdoc />
    public async Task<GuestSessionInfo?> ValidateSessionAsync(Guid grantId, CancellationToken ct = default) =>
        (await ReadSessionAsync(grantId, ct)).Session;

    /// <inheritdoc />
    public async Task<GuestSessionReading> ReadSessionAsync(Guid grantId, CancellationToken ct = default)
    {
        var now = Now();
        if (await FindGuestAsync(_grants, grantId, ct) is not { IsRevoked: false, ExpiresAt: not null, ActivatedAt: not null } grant
            || OAuthGrantState.IsExpiredAt(grant.ExpiresAt, now))
            return new GuestSessionReading(null, Paused: false);

        // A paused maker may give nothing, so a link that shows nothing is asked about again: the pause or the resume may
        // have been stored since the first question.
        if (await _grants.IsMadeByPausedMemberAsync(grantId, ct))
            return new GuestSessionReading(null, Paused: true);
        return await SessionOfAsync(grant, now, ct) is { } session
            ? new GuestSessionReading(session, Paused: false)
            : new GuestSessionReading(null, await _grants.IsMadeByPausedMemberAsync(grantId, ct));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<GuestLinkInfo>> GetGuestLinksAsync(
        Guid dataOwnerSubjectId,
        bool includeDismissed = false,
        CancellationToken ct = default)
    {
        var grants = await _grants.GetGuestLinksAsync(dataOwnerSubjectId, includeDismissed, ct);

        return grants.Select(MapToInfo).ToList().AsReadOnly();
    }

    /// <inheritdoc />
    public async Task<bool> RevokeAsync(Guid grantId, Guid requestingSubjectId, CancellationToken ct = default)
    {
        await using var unit = await DbUnitOfWork.OpenAsync(_contexts, ct);
        var grant = await FindGuestAsync(new OAuthGrantRepository(unit), grantId, ct);

        if (grant is null || grant.IsRevoked) return false;

        if (grant.SubjectId != requestingSubjectId && grant.CreatedBySubjectId != requestingSubjectId)
        {
            _logger.LogWarning(
                "Subject {RequestingSubjectId} attempted to revoke guest grant {GrantId} owned by {SubjectId}",
                requestingSubjectId, grantId, grant.SubjectId);
            return false;
        }

        await unit.CommitAsync(
            async token =>
            {
                await _grantRevocation.StageAsync(unit, grant, Now(), token);
                await unit.Context.SaveChangesAsync(token);
            },
            ct);

        _logger.LogInformation(
            "Guest link {GrantId} revoked by {RequestingSubjectId}", grantId, requestingSubjectId);
        return true;
    }

    /// <inheritdoc />
    public async Task<bool> DismissAsync(Guid grantId, Guid requestingSubjectId, CancellationToken ct = default)
    {
        var now = Now();

        var grant = await FindGuestAsync(_grants, grantId, ct);

        if (grant is null || grant.DismissedAt is not null) return false;

        if (grant.SubjectId != requestingSubjectId && grant.CreatedBySubjectId != requestingSubjectId)
        {
            _logger.LogWarning(
                "Subject {RequestingSubjectId} attempted to dismiss guest grant {GrantId} owned by {SubjectId}",
                requestingSubjectId, grantId, grant.SubjectId);
            return false;
        }

        var isTerminal = grant.RevokedAt.HasValue || OAuthGrantState.IsExpiredAt(grant.ExpiresAt, now);
        if (!isTerminal)
        {
            _logger.LogWarning(
                "Subject {RequestingSubjectId} attempted to dismiss non-terminal guest grant {GrantId}",
                requestingSubjectId, grantId);
            return false;
        }

        try
        {
            await _grants.DismissAsync(grant.Id, now, ct);
        }
        finally
        {
            _sessionCache.Evict(grant.TenantId, grant.Id);
        }

        _logger.LogInformation("Guest link {GrantId} dismissed by {RequestingSubjectId}", grantId, requestingSubjectId);
        return true;
    }

    /// <inheritdoc />
    public Task<bool> HasRedeemableCodeAsync(CancellationToken ct = default) =>
        _grants.HasRedeemableGuestCodeAsync(Now(), ct);

    /// <summary>The grant <paramref name="grantId"/> if it is a guest link, in any state.</summary>
    private static async Task<OAuthGrantRecord?> FindGuestAsync(IOAuthGrantRepository grants, Guid grantId, CancellationToken ct)
    {
        var grant = await grants.GetAsync(grantId, ct);
        return grant is { GrantType: OAuthGrantTypes.Guest } ? grant : null;
    }

    private DateTime Now() => _time.GetUtcNow().UtcDateTime;

    private static string GenerateCode() => RandomNumberGenerator.GetString(CodeAlphabet, CodeLength);

    private static string FormatCode(string code)
    {
        return $"{code[..3]}-{code[3..]}";
    }

    /// <summary>
    /// What <paramref name="grant"/> shows now: what it was made with, no wider than what its maker may still give
    /// (<see cref="GrantCeiling.OfMembership"/>), and null when they may give nothing of it. A link of a platform admin
    /// is as it was made, and so is one that names no maker.
    /// </summary>
    private async Task<GuestSessionInfo?> SessionOfAsync(OAuthGrantRecord grant, DateTime now, CancellationToken ct)
    {
        var session = ToSession(grant);
        if (grant.CreatedBySubjectId is not { } maker)
            return session;

        var read = await _members.ReadSubjectMembershipAsync(maker, grant.TenantId, now, ct);
        if (read is { IsPlatformAdmin: true })
            return session;
        if (read is not { IsActive: true, Membership: { } held } || GrantCeiling.OfMembership(held) is not { } ceiling)
            return null;

        var scopes = Scope.Common(Scope.NormalizeGuest(grant.Scopes), ceiling.Scopes);
        return scopes.Count == 0
            ? null
            : session with
            {
                Scopes = [.. scopes.Order(StringComparer.Ordinal)],
                ExpiresAt = TimeBounds.Earlier(session.ExpiresAt, ceiling.AccessEndsAt),
                LimitTo24Hours = session.LimitTo24Hours || ceiling.HistoryClamped,
            };
    }

    private static GuestSessionInfo ToSession(OAuthGrantRecord grant) =>
        new(
            grant.Id,
            grant.TenantId,
            grant.SubjectId,
            grant.Scopes,
            grant.Label,
            grant.ExpiresAt!.Value,
            grant.LimitTo24Hours);

    private GuestLinkInfo MapToInfo(OAuthGrantRecord grant)
    {
        var now = Now();
        var status = grant.RevokedAt.HasValue
            ? GuestLinkStatus.Revoked
            : OAuthGrantState.IsExpiredAt(grant.ExpiresAt, now)
                ? GuestLinkStatus.Expired
                : grant.ActivatedAt.HasValue
                    ? GuestLinkStatus.Active
                    : GuestLinkStatus.Pending;

        return new GuestLinkInfo
        {
            Id = grant.Id,
            DataOwnerSubjectId = grant.SubjectId,
            CreatedBySubjectId = grant.CreatedBySubjectId ?? grant.SubjectId,
            Label = grant.Label ?? string.Empty,
            Scopes = Scope.ForDisplay(grant.Scopes, grant.GrantType),
            CreatedAt = grant.CreatedAt,
            ExpiresAt = grant.ExpiresAt ?? grant.CreatedAt + LinkLifetime,
            ActivatedAt = grant.ActivatedAt,
            ActivatedIp = grant.ActivatedIp,
            RevokedAt = grant.RevokedAt,
            DismissedAt = grant.DismissedAt,
            Status = status,
        };
    }
}
