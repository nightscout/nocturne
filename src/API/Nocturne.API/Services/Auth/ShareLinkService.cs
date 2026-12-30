using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nocturne.API.Helpers;
using Nocturne.Core.Contracts.Auth;
using Nocturne.API.Models.Responses;
using Nocturne.API.Multitenancy;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Security;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Auth;

/// <summary>
/// The one member of <see cref="IShareLinkService"/> a share or guest viewer is allowed to reach, and
/// the reader of the owner's display preferences for any caller that needs the tenant's units.
/// </summary>
/// <remarks>
/// Separate so that <c>TenantAppearanceController</c>, which answers share and guest viewers,
/// does not depend on an interface carrying <see cref="IShareLinkService.RevealAsync"/>.
/// Nothing routes an anonymous caller there today; the narrower seam is what keeps that true when
/// someone adds the next member.
/// </remarks>
public interface ITenantAppearanceReader
{
    /// <summary>
    /// The appearance a share or guest viewer renders the tenant's data with: the longest-standing
    /// owner's display preferences, narrowed by <see cref="UserDisplayPreferences.ToPresentationOnly"/>.
    /// All-null when the tenant has no owner or the owner saved nothing, which leaves the viewer
    /// on the frontend's own defaults.
    /// </summary>
    Task<UserDisplayPreferences> GetTenantAppearanceAsync(Guid tenantId, CancellationToken ct = default);
}

/// <summary>
/// Manages a tenant's single public share link: its token, the Public subject's read role, and
/// the 24-hour/full-history scope. The membership tables are not RLS-scoped, so tenant isolation
/// comes from the explicit tenant-id predicate on every query; those predicates must be preserved.
/// </summary>
public interface IShareLinkService : ITenantAppearanceReader
{
    /// <summary>
    /// Reports the link's state. <see cref="ShareLinkDto.Url"/> is always null, so the secret
    /// stays off every render of the settings page.
    /// </summary>
    Task<ShareLinkDto> GetAsync(Guid tenantId, CancellationToken ct = default);

    /// <summary>
    /// Returns the live link's URL, decrypted from the stored ciphertext, leaving the URL null and
    /// <see cref="ShareLinkDto.CanReveal"/> false in the cases
    /// <see cref="TenantRecord.ShareTokenEncrypted"/> lists. Callers audit this; it hands out a
    /// credential.
    /// </summary>
    Task<ShareLinkDto> RevealAsync(Guid tenantId, CancellationToken ct = default);

    /// <summary>
    /// Mints a new token, replacing any existing one, and returns the resulting
    /// <see cref="ShareLinkDto.Url"/>. The previous link stops resolving immediately.
    /// </summary>
    /// <remarks>
    /// A commit that landed but reported failure is run again, and <c>allows</c> then reads the link this call made. It
    /// is the only link <c>allows</c> is given with a URL.
    /// </remarks>
    /// <inheritdoc cref="SetScopesAsync"/>
    Task<ShareLinkDto?> RotateAsync(
        Guid tenantId, Func<ShareLinkDto, bool>? allows, CallerStanding? caller, CancellationToken ct = default);

    /// <inheritdoc cref="SetScopesAsync" path="/exception"/>
    Task<ShareLinkDto> DisableAsync(Guid tenantId, CallerStanding? caller, CancellationToken ct = default);

    /// <summary>Choose whether anonymous viewers see full history or only the last 24 hours.</summary>
    /// <inheritdoc cref="SetScopesAsync"/>
    Task<ShareLinkDto?> SetFullHistoryAsync(
        Guid tenantId, bool fullHistory, Func<ShareLinkDto, bool>? allows, CallerStanding? caller,
        CancellationToken ct = default);

    /// <summary>
    /// Replace the data categories anonymous viewers can see. <paramref name="scopes"/> must be a
    /// subset of <see cref="Scope.PublicShareScopes"/>; an empty list leaves the link
    /// live but shares nothing. Any role grant on the Public subject is dropped so these scopes are
    /// authoritative.
    /// </summary>
    /// <remarks>
    /// <paramref name="allows"/> says whether the caller may change the link as read under the locks; it is null when
    /// nothing about the link bounds the caller. <paramref name="caller"/> is the member who makes the change; null for a
    /// caller held to no membership.
    /// </remarks>
    /// <returns>The link as written; null, with nothing written, when <paramref name="allows"/> refuses it.</returns>
    /// <exception cref="CallerAccessLoweredException"><paramref name="caller"/> holds less than the change was judged on.</exception>
    Task<ShareLinkDto?> SetScopesAsync(
        Guid tenantId, IReadOnlyList<string> scopes, Func<ShareLinkDto, bool>? allows, CallerStanding? caller,
        CancellationToken ct = default);

    /// <summary>
    /// Share <paramref name="scope"/>, or stop sharing it, and leave every other category as the link is read under the
    /// locks (<see cref="ShareLinkService.Switched"/>). <paramref name="scope"/> is one of
    /// <see cref="Scope.PublicShareScopes"/>.
    /// </summary>
    /// <inheritdoc cref="SetScopesAsync"/>
    Task<ShareLinkDto?> SwitchScopeAsync(
        Guid tenantId, string scope, bool shared, Func<ShareLinkDto, bool>? allows, CallerStanding? caller,
        CancellationToken ct = default);
}

/// <inheritdoc />
/// <remarks>
/// Each write goes through <see cref="ChangeAsync"/>, which edits the tenant's token columns and the Public
/// membership together, on one <see cref="DbUnitOfWork"/>, so a rotate or disable cannot leave a link resolving onto
/// grants it should not have, or the other way round.
/// </remarks>
public sealed class ShareLinkService : IShareLinkService
{
    private const int MaxTokenAttempts = 5;

    private readonly INocturneDbContextFactory _contexts;
    private readonly ITenantRepository _tenants;
    private readonly ITenantMembershipRepository _members;
    private readonly IShareTokenGenerator _tokenGenerator;
    private readonly ShareTokenCacheService _shareTokenCache;
    private readonly PublicAccessCacheService _publicAccessCache;
    private readonly ISecretEncryptionService _secrets;
    private readonly ILogger<ShareLinkService> _logger;
    private readonly BaseDomainOptions _baseDomain;
    private readonly IAccountLinkRoute _linkRoute;

    public ShareLinkService(
        INocturneDbContextFactory contexts,
        ITenantRepository tenants,
        ITenantMembershipRepository members,
        IShareTokenGenerator tokenGenerator,
        ShareTokenCacheService shareTokenCache,
        PublicAccessCacheService publicAccessCache,
        ISecretEncryptionService secrets,
        ILogger<ShareLinkService> logger,
        IOptions<BaseDomainOptions> baseDomain,
        IAccountLinkRoute linkRoute)
    {
        _contexts = contexts ?? throw new ArgumentNullException(nameof(contexts));
        _tenants = tenants ?? throw new ArgumentNullException(nameof(tenants));
        _members = members ?? throw new ArgumentNullException(nameof(members));
        _tokenGenerator = tokenGenerator;
        _shareTokenCache = shareTokenCache;
        _publicAccessCache = publicAccessCache;
        _secrets = secrets;
        _logger = logger;
        _baseDomain = baseDomain.Value;
        _linkRoute = linkRoute;
    }

    public async Task<ShareLinkDto> GetAsync(Guid tenantId, CancellationToken ct = default)
    {
        var (tenant, member) = await ReadAsync(_tenants, _members, tenantId, ct);
        return ToDto(tenant, member);
    }

    public async Task<ShareLinkDto> RevealAsync(Guid tenantId, CancellationToken ct = default)
    {
        var (tenant, member) = await ReadAsync(_tenants, _members, tenantId, ct);
        return ToDto(tenant, member, DecryptToken(tenant), attemptedDecrypt: true);
    }

    /// <summary>The tenant and its Public membership.</summary>
    private static async Task<(TenantRecord Tenant, TenantMemberRecord? Member)> ReadAsync(
        ITenantRepository tenants, ITenantMembershipRepository members, Guid tenantId, CancellationToken ct)
    {
        var tenant = await tenants.GetAsync(tenantId, ct)
            ?? throw new InvalidOperationException($"Tenant {tenantId} not found");
        var member = await members.FindPublicMemberAsync(tenantId, ct);
        return (tenant, member);
    }

    /// <inheritdoc />
    public Task<ShareLinkDto?> RotateAsync(
        Guid tenantId, Func<ShareLinkDto, bool>? allows, CallerStanding? caller, CancellationToken ct = default) =>
        ChangeAsync(tenantId, allows, caller, async (share, token) =>
        {
            var publicMemberId = share.PublicMemberId;
            var minted = await GenerateUniqueTokenAsync(share.TenantRows, token);
            var now = NocturneDbContext.AtStoredPrecision(DateTime.UtcNow);
            await share.TenantRows.SetShareTokenAsync(
                tenantId, new ShareTokenState(CredentialHash.ShareToken(minted), EncryptToken(minted), now), token);

            // On first enable, leave the Public subject with the default public scopes alone, and
            // default to a 24-hour window. Re-rotation only swaps the token: the owner's chosen
            // scopes and window are preserved.
            if (share.Tenant.ShareTokenHash is null)
            {
                await ReplaceAccessAsync(share, Scope.DefaultPublicShareScopes, token);
                await share.Members.SetLimitTo24HoursAsync(tenantId, publicMemberId, true, now, token);
            }

            return minted;
        }, ct);

    /// <inheritdoc />
    public async Task<ShareLinkDto> DisableAsync(Guid tenantId, CallerStanding? caller, CancellationToken ct = default) =>
        (await ChangeAsync(tenantId, allows: null, caller, async (share, token) =>
        {
            await share.TenantRows.SetShareTokenAsync(tenantId, ShareTokenState.Off, token);
            // Remove the Public subject's roles and scopes so anonymous read no longer resolves.
            if (share.Member is not null)
                await ReplaceAccessAsync(share, null, token);
            return null;
        }, ct))!;

    /// <inheritdoc />
    public Task<ShareLinkDto?> SetFullHistoryAsync(
        Guid tenantId, bool fullHistory, Func<ShareLinkDto, bool>? allows, CallerStanding? caller,
        CancellationToken ct = default) =>
        ChangeAsync(tenantId, allows, caller, async (share, token) =>
        {
            await share.Members.SetLimitTo24HoursAsync(
                tenantId, share.PublicMemberId, !fullHistory, DateTime.UtcNow, token);
            return null;
        }, ct);

    /// <inheritdoc />
    public Task<ShareLinkDto?> SetScopesAsync(
        Guid tenantId, IReadOnlyList<string> scopes, Func<ShareLinkDto, bool>? allows, CallerStanding? caller,
        CancellationToken ct = default) =>
        ReplaceScopesAsync(tenantId, scopes, _ => scopes, allows, caller, ct);

    /// <inheritdoc />
    public Task<ShareLinkDto?> SwitchScopeAsync(
        Guid tenantId, string scope, bool shared, Func<ShareLinkDto, bool>? allows, CallerStanding? caller,
        CancellationToken ct = default) =>
        ReplaceScopesAsync(tenantId, [scope], stored => Switched(stored, scope, shared), allows, caller, ct);

    /// <summary>What a link that shares <paramref name="scopes"/> shares once <paramref name="scope"/> is switched.</summary>
    internal static IReadOnlyList<string> Switched(IEnumerable<string> scopes, string scope, bool shared) =>
        shared ? [.. scopes.Union([scope])] : [.. scopes.Except([scope])];

    /// <summary>
    /// Stores what <paramref name="chosen"/> makes of the categories the link shares under the locks. The caller asked
    /// for <paramref name="named"/>.
    /// </summary>
    private async Task<ShareLinkDto?> ReplaceScopesAsync(
        Guid tenantId,
        IReadOnlyList<string> named,
        Func<IReadOnlyList<string>, IReadOnlyList<string>> chosen,
        Func<ShareLinkDto, bool>? allows,
        CallerStanding? caller,
        CancellationToken ct)
    {
        var invalid = named.Where(s => !Scope.PublicShareScopes.Contains(s)).ToList();
        if (invalid.Count > 0)
            throw new ArgumentException($"Invalid public share scopes: {LogText.QuoteList(invalid)}", nameof(named));

        return await ChangeAsync(tenantId, allows, caller, async (share, token) =>
        {
            // Drop any role grant so the chosen scopes are authoritative. This also migrates legacy
            // links (which carried the Viewer role) onto the direct-permission model on first edit.
            await ReplaceAccessAsync(share, chosen(ComputeScopes(share.Member)).Distinct().ToList(), token);
            return null;
        }, ct);
    }

    /// <summary>Leaves the Public membership with <paramref name="permissions"/> alone, and no role.</summary>
    private static async Task ReplaceAccessAsync(
        ShareUnderLocks share, IReadOnlyList<string>? permissions, CancellationToken ct)
    {
        var (tenantId, memberId, now) = (share.Tenant.Id, share.PublicMemberId, DateTime.UtcNow);
        if (share.Member!.Roles.Count > 0)
        {
            await share.Members.ReplaceRolesAsync(
                tenantId, memberId, share.Member.Roles.Select(r => r.RoleId).ToList(), [], now, ct);
        }

        await share.Members.SetDirectPermissionsAsync(tenantId, memberId, permissions, now, ct);
    }

    /// <summary>
    /// Runs <paramref name="change"/> on the share as read under its locks, in the order <c>MembershipLock</c>
    /// states, once <paramref name="caller"/> still holds what the change was judged on and
    /// <paramref name="allows"/> accepts the link. Commits it, and answers with the link as written; null, with nothing
    /// written, when <paramref name="allows"/> refuses.
    /// </summary>
    /// <remarks>
    /// <paramref name="change"/> stages the change and returns the token it minted, or null when it minted none. It runs
    /// again when the transaction is retried.
    /// </remarks>
    private async Task<ShareLinkDto?> ChangeAsync(
        Guid tenantId,
        Func<ShareLinkDto, bool>? allows,
        CallerStanding? caller,
        Func<ShareUnderLocks, CancellationToken, Task<string?>> change,
        CancellationToken ct)
    {
        // Kept across attempts: a commit that landed but reported failure is run again, and the second attempt
        // reads the hash the first one stored.
        var mintedByHash = new Dictionary<string, string>();
        await using var unit = await DbUnitOfWork.OpenForTenantAsync(_contexts, tenantId, ct);
        var tenants = new TenantRepository(unit);
        var members = new TenantMembershipRepository(unit, _linkRoute);

        return await unit.CommitAsync<ShareLinkDto?>(AttemptAsync, ct: ct);

        async Task<ShareLinkDto?> AttemptAsync(CancellationToken token)
        {
            await TenantMembershipRepository.LockSiteAccessAsync(unit, tenantId, token);
            if (await members.FindPublicMemberAsync(tenantId, token) is { } publicMember)
                await unit.LockMembershipAsync(tenantId, publicMember.SubjectId, token);
            await TenantMembershipRepository.RequireCallerAsync(unit, tenantId, caller, token);

            var (tenant, member) = await ReadAsync(tenants, members, tenantId, token);
            unit.EvictAtEnd(() => _publicAccessCache.Evict(tenantId));
            if (tenant.ShareTokenHash is { } read)
                unit.EvictAtEnd(() => _shareTokenCache.EvictByHash(read));
            var mintedBefore = tenant.ShareTokenHash is { } found ? mintedByHash.GetValueOrDefault(found) : null;
            if (allows?.Invoke(ToDto(tenant, member, mintedBefore)) == false)
                return null;

            var minted = await change(new ShareUnderLocks(tenants, members, tenant, member), token);
            if (minted is not null)
                mintedByHash[CredentialHash.ShareToken(minted)] = minted;
            await unit.Context.SaveChangesAsync(token);

            var (writtenTenant, writtenMember) = await ReadAsync(tenants, members, tenantId, token);
            return ToDto(writtenTenant, writtenMember, minted);
        }
    }

    /// <summary>The share as a change read it under its locks, and the writers on the change's unit.</summary>
    private sealed record ShareUnderLocks(
        TenantRepository TenantRows, TenantMembershipRepository Members, TenantRecord Tenant, TenantMemberRecord? Member)
    {
        public Guid PublicMemberId =>
            Member?.Id ?? throw new InvalidOperationException("Public subject membership not found");
    }

    /// <inheritdoc />
    public async Task<UserDisplayPreferences> GetTenantAppearanceAsync(Guid tenantId, CancellationToken ct = default)
    {
        var ownerPreferences = await _members.GetEarliestOwnerPreferencesAsync(tenantId, ct);
        return UserDisplayPreferences.Deserialize(ownerPreferences).ToPresentationOnly();
    }

    /// <summary>
    /// Mints a token whose digest is not already stored. Returns the token itself; the caller
    /// stores <see cref="CredentialHash.ShareToken"/> of it.
    /// </summary>
    private async Task<string> GenerateUniqueTokenAsync(ITenantRepository tenants, CancellationToken ct)
    {
        for (var attempt = 0; attempt < MaxTokenAttempts; attempt++)
        {
            var candidate = _tokenGenerator.Generate();
            if (!await tenants.ShareTokenHashExistsAsync(CredentialHash.ShareToken(candidate), ct))
                return candidate;
        }

        throw new InvalidOperationException("Unable to generate a unique share token after several attempts");
    }

    /// <summary>
    /// Projects the share link. <paramref name="token"/> is supplied by the paths entitled to hand
    /// the secret back: rotate, which has just minted it, and reveal, which has just decrypted it.
    /// Every other path reports only that a link exists, and in what shape.
    /// </summary>
    /// <remarks>
    /// <paramref name="attemptedDecrypt"/> is true on the reveal path, where
    /// <paramref name="token"/> is the outcome of an actual decrypt and so a null one settles
    /// <see cref="ShareLinkDto.CanReveal"/>. Off the reveal path the columns are all there is to go
    /// on, and they cannot see the changed-key case <see cref="TenantRecord.ShareTokenEncrypted"/>
    /// describes.
    /// </remarks>
    private ShareLinkDto ToDto(
        TenantRecord tenant,
        TenantMemberRecord? member,
        string? token = null,
        bool attemptedDecrypt = false)
    {
        var enabled = tenant.ShareTokenHash != null;
        return new ShareLinkDto
        {
            Enabled = enabled,
            Url = token != null ? ShareUrl(token) : null,
            RedactedUrl = enabled ? ShareUrl(new string('•', ShareTokenGenerator.TokenLength)) : null,
            CanReveal = attemptedDecrypt
                ? token != null
                : enabled && tenant.ShareTokenEncrypted != null && _secrets.IsConfigured,
            FullHistory = member?.WithLimitOfLink(enabled) is { LimitTo24Hours: false },
            Scopes = ComputeScopes(member),
            LinkCreatedAt = tenant.ShareTokenSetAt,
            LastAccessedAt = tenant.ShareLastAccessedAt,
        };
    }

    private string? ShareUrl(string token) => _baseDomain.ShareOrigin(token);

    /// <summary>
    /// Ciphertext of <paramref name="token"/>, or null when it could not be produced. Minting is
    /// not refused over it; see <see cref="TenantRecord.ShareTokenEncrypted"/>.
    /// </summary>
    private string? EncryptToken(string token)
    {
        if (!_secrets.IsConfigured)
            return null;

        try
        {
            return _secrets.Encrypt(token);
        }
        catch (Exception ex) when (ex is SecretEncryptionNotConfiguredException or CryptographicException)
        {
            _logger.LogWarning(ex, "Could not keep a recoverable copy of the share token; the owner will have to rotate to see the link");
            return null;
        }
    }

    /// <summary>
    /// The token behind <paramref name="tenant"/>'s live link, or null in any of the cases
    /// <see cref="TenantRecord.ShareTokenEncrypted"/> lists. This is the only place the third of
    /// them is detectable.
    /// </summary>
    private string? DecryptToken(TenantRecord tenant)
    {
        if (tenant.ShareTokenHash == null || tenant.ShareTokenEncrypted == null || !_secrets.IsConfigured)
            return null;

        if (_secrets.TryDecrypt(tenant.ShareTokenEncrypted, out var token))
            return token;

        _logger.LogWarning("Stored share token did not decrypt for tenant {TenantId}", tenant.Id);
        return null;
    }

    /// <summary>The categories the link serves an anonymous viewer (<see cref="Scope.PublicShareOf"/>).</summary>
    private static List<string> ComputeScopes(TenantMemberRecord? member) =>
        member is null ? [] : [.. Scope.PublicShareOf([.. member.EffectivePermissions()], member.DirectPermissions)];
}
