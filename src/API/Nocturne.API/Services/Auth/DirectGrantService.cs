using System.Security.Cryptography;
using System.Text.Json;
using Nocturne.API.Middleware.Handlers;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Auth;

/// <summary>
/// Creates, lists, and revokes direct grant tokens: <c>noc_</c> opaque bearer tokens, and tokens of
/// Nightscout's form for its subjects API.
/// Shared by the self-service <see cref="Controllers.Authentication.DirectGrantController"/> and the platform-admin
/// tenant grant endpoints so token generation and hashing live in one place.
/// </summary>
/// <remarks>
/// Each operation runs on a unit of work the service opens and commits itself. A self-service
/// caller passes no tenant and the unit reads as the request's reader. Only a caller behind the
/// <c>platform_admin</c> role gate (<see cref="Controllers.V4.PlatformAdmin.TenantDirectGrantController"/>)
/// may pin another tenant, as its context pin did before the service owned the unit; a route or
/// body value must never reach the pin from anywhere else. Grant rows are tenant-scoped, so the
/// unit's tenant decides which grants are visible and which tenant a new grant is bound to.
/// </remarks>
/// <seealso cref="DirectGrantTokenHandler"/>
public interface IDirectGrantService
{
    /// <summary>
    /// Creates a new direct grant for <paramref name="subjectId"/>. The plaintext token is
    /// returned once and cannot be retrieved again.
    /// </summary>
    /// <param name="pinnedTenantId">The tenant to create the grant on; null for the request's.</param>
    /// <param name="subjectId">The subject the grant is issued to.</param>
    /// <param name="label">The human-readable label.</param>
    /// <param name="scopes">The requested scopes; normalized before storage.</param>
    /// <param name="expiresAt">
    /// When the grant stops authenticating; null issues an open-ended grant. Rejected when it is
    /// not in the future — see <see cref="Validators.Auth.CreateDirectGrantRequestValidator"/>.
    /// </param>
    /// <param name="limitTo24Hours">
    /// Whether the grant may read only the last 24 hours of time-series data. The caller decides
    /// whether its own limit is inherited.
    /// </param>
    /// <param name="ipAddress">The caller's IP address, for the audit trail.</param>
    /// <param name="userAgent">The caller's user agent, for the audit trail.</param>
    /// <param name="maker">
    /// The member who made the grant for <paramref name="subjectId"/>, a device credential's maker;
    /// null for a grant the subject makes for itself. When set, the grant ends no later than the maker's
    /// membership, re-read under the maker's lock (<see cref="IOAuthGrantRepository.CreateMadeAsync"/>).
    /// </param>
    /// <param name="actor">
    /// Who performed the action when it was not the grant's own subject. Leave null on the
    /// self-service path, where the subject acts for themselves; supplying an actor also files the
    /// event under <see cref="AuthAuditEventType.PlatformAdminGrantIssued"/>.
    /// </param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The created grant, or an error message describing the invalid input.</returns>
    /// <exception cref="MemberAccessChangedException">The maker was removed before the grant was stored.</exception>
    Task<DirectGrantCreationResult> CreateAsync(
        Guid? pinnedTenantId,
        Guid subjectId,
        string label,
        IReadOnlyCollection<string>? scopes,
        DateTime? expiresAt,
        bool limitTo24Hours,
        string? ipAddress,
        string? userAgent,
        CredentialMaker? maker,
        AuthAuditActor? actor = null,
        CancellationToken ct = default);

    /// <summary>
    /// Creates a direct grant on the request's tenant whose token has the form Nightscout gives a
    /// subject (<see cref="LegacyNightscoutToken.Of"/>). The full digest is stored, so the token can be
    /// shown again. The grant has no expiry of its own.
    /// </summary>
    /// <param name="subjectId">The subject the grant is issued to.</param>
    /// <param name="label">The human-readable label, which the token's prefix is taken from.</param>
    /// <param name="scopes">The requested scopes; normalized before storage.</param>
    /// <param name="roleNames">The roles the scopes were worked out from, kept to be shown.</param>
    /// <param name="notes">The subject's notes, kept to be shown.</param>
    /// <param name="limitTo24Hours">As for <see cref="CreateAsync"/>.</param>
    /// <param name="hashedSecret">
    /// The SHA-1 of the API secret the caller signed in with, for <see cref="LegacyNightscoutToken.DigestOf"/>;
    /// null for a random digest.
    /// </param>
    /// <param name="maker">As for <see cref="CreateAsync"/>.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The created grant, or an error message describing the invalid input.</returns>
    /// <exception cref="MemberAccessChangedException">The maker was removed before the grant was stored.</exception>
    Task<DirectGrantCreationResult> CreateNightscoutTokenAsync(
        Guid subjectId,
        string label,
        IReadOnlyCollection<string>? scopes,
        IReadOnlyList<string> roleNames,
        string? notes,
        bool limitTo24Hours,
        string? hashedSecret,
        CredentialMaker? maker,
        CancellationToken ct = default);

    /// <summary>
    /// Lists non-revoked direct grants, newest first. Never returns token material.
    /// </summary>
    /// <param name="pinnedTenantId">The tenant to list; null for the request's.</param>
    /// <param name="subjectId">
    /// When set, only grants issued to this subject; when null, every grant on the tenant. Passed
    /// explicitly so a caller cannot widen the read to the whole tenant by omitting it.
    /// </param>
    /// <param name="ct">The cancellation token.</param>
    Task<List<DirectGrantDto>> ListAsync(
        Guid? pinnedTenantId, Guid? subjectId, CancellationToken ct = default);

    /// <summary>
    /// Revokes a direct grant by setting its <c>RevokedAt</c> timestamp. Idempotent.
    /// </summary>
    /// <param name="pinnedTenantId">The tenant the grant is on; null for the request's.</param>
    /// <param name="grantId">The grant to revoke.</param>
    /// <param name="subjectId">When set, the grant must belong to this subject.</param>
    /// <param name="ipAddress">The caller's IP address, for the audit trail.</param>
    /// <param name="userAgent">The caller's user agent, for the audit trail.</param>
    /// <param name="actor">
    /// Who performed the action when it was not the grant's own subject; see
    /// <see cref="CreateAsync"/>.
    /// </param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns><c>true</c> when the grant was found (revoked now or already); <c>false</c> otherwise.</returns>
    Task<bool> RevokeAsync(
        Guid? pinnedTenantId,
        Guid grantId,
        Guid? subjectId,
        string? ipAddress,
        string? userAgent,
        AuthAuditActor? actor = null,
        CancellationToken ct = default);

    /// <summary>
    /// Removes the expiry of device credential <paramref name="grantId"/> on the request's tenant, so
    /// it does not stop when the member who set it up leaves, as
    /// <see cref="IOAuthGrantRepository.KeepDeviceCredentialAsync"/> does, holding the keeper's lock
    /// (<see cref="MemberCreations.LockKeeperAsync"/>).
    /// </summary>
    /// <param name="grantId">The device credential.</param>
    /// <param name="keeperSubjectId">The caller who keeps it.</param>
    /// <param name="keeperReadAsMember">Whether the request read the keeper as a member of its tenant.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>False when it is not an unrevoked device credential.</returns>
    /// <exception cref="MemberAccessChangedException">
    /// The keeper's direct reason was removed or given an end before the keep was stored; nothing is changed.
    /// </exception>
    Task<bool> KeepDeviceCredentialAsync(
        Guid grantId, Guid keeperSubjectId, bool keeperReadAsMember, CancellationToken ct = default);
}

/// <summary>
/// The outcome of a direct grant creation: either the created grant with its single-use
/// plaintext token, or an error message describing the invalid input.
/// </summary>
public sealed record DirectGrantCreationResult(CreateDirectGrantResponse? Response, string? Error)
{
    public static DirectGrantCreationResult Created(CreateDirectGrantResponse response) => new(response, null);
    public static DirectGrantCreationResult Invalid(string error) => new(null, error);
}

/// <inheritdoc cref="IDirectGrantService"/>
public class DirectGrantService : IDirectGrantService
{
    private const string TokenPrefix = "noc_";
    private const int TokenRandomBytes = 32;

    private readonly INocturneDbContextFactory _contexts;
    private readonly IAuthAuditService _auditService;
    private readonly GrantRevocationService _grantRevocation;
    private readonly TimeProvider _time;
    private readonly ILogger<DirectGrantService> _logger;

    public DirectGrantService(
        INocturneDbContextFactory contexts,
        IAuthAuditService auditService,
        GrantRevocationService grantRevocation,
        TimeProvider time,
        ILogger<DirectGrantService> logger)
    {
        _contexts = contexts ?? throw new ArgumentNullException(nameof(contexts));
        _auditService = auditService;
        _grantRevocation = grantRevocation;
        _time = time;
        _logger = logger;
    }

    private ValueTask<DbUnitOfWork> OpenAsync(Guid? pinnedTenantId, CancellationToken ct) =>
        pinnedTenantId is { } tenantId
            ? DbUnitOfWork.OpenForTenantAsync(_contexts, tenantId, ct)
            : DbUnitOfWork.OpenAsync(_contexts, ct);

    /// <inheritdoc />
    public Task<DirectGrantCreationResult> CreateAsync(
        Guid? pinnedTenantId,
        Guid subjectId,
        string label,
        IReadOnlyCollection<string>? scopes,
        DateTime? expiresAt,
        bool limitTo24Hours,
        string? ipAddress,
        string? userAgent,
        CredentialMaker? maker,
        AuthAuditActor? actor = null,
        CancellationToken ct = default) =>
        MintAsync(
            _ => (TokenPrefix + Base64UrlEncode(RandomNumberGenerator.GetBytes(TokenRandomBytes)), null),
            pinnedTenantId, subjectId, label, scopes, expiresAt, limitTo24Hours, ipAddress, userAgent, maker, actor,
            roleNames: null, notes: null, ct);

    /// <inheritdoc />
    public Task<DirectGrantCreationResult> CreateNightscoutTokenAsync(
        Guid subjectId,
        string label,
        IReadOnlyCollection<string>? scopes,
        IReadOnlyList<string> roleNames,
        string? notes,
        bool limitTo24Hours,
        string? hashedSecret,
        CredentialMaker? maker,
        CancellationToken ct = default) =>
        MintAsync(
            id =>
            {
                var digest = hashedSecret is null
                    ? LegacyNightscoutToken.RandomDigest()
                    : LegacyNightscoutToken.DigestOf(hashedSecret, id.ToString());
                return (LegacyNightscoutToken.Of(label, digest), digest);
            },
            pinnedTenantId: null, subjectId, label, scopes, expiresAt: null, limitTo24Hours,
            ipAddress: null, userAgent: null, maker, actor: null, roleNames, notes, ct);

    /// <remarks>
    /// <paramref name="mint"/> makes the token for the id the grant gets, and the digest it is a prefix of when
    /// it has Nightscout's form.
    /// </remarks>
    private async Task<DirectGrantCreationResult> MintAsync(
        Func<Guid, (string Plaintext, string? LegacyDigest)> mint,
        Guid? pinnedTenantId,
        Guid subjectId,
        string label,
        IReadOnlyCollection<string>? scopes,
        DateTime? expiresAt,
        bool limitTo24Hours,
        string? ipAddress,
        string? userAgent,
        CredentialMaker? maker,
        AuthAuditActor? actor,
        IReadOnlyList<string>? roleNames,
        string? notes,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(label))
        {
            return DirectGrantCreationResult.Invalid("Label is required");
        }

        if (scopes == null || scopes.Count == 0)
        {
            return DirectGrantCreationResult.Invalid("At least one scope is required");
        }

        var normalizedScopes = Scope.Normalize(scopes).ToList();
        if (normalizedScopes.Count == 0)
        {
            return DirectGrantCreationResult.Invalid("No valid scopes provided");
        }

        var newGrantId = Guid.CreateVersion7();
        var (plaintextToken, legacyDigest) = mint(newGrantId);

        await using var unit = await OpenAsync(pinnedTenantId, ct);
        var grants = new OAuthGrantRepository(unit);
        // Also store the SHA-1 of the token so uploaders that use the legacy Nightscout
        // api-secret protocol (Loop, AAPS, Trio, iAPS), which pre-hash the value with SHA-1
        // before sending, authenticate with this same token via ApiKeyHandler's legacy path.
        var legacySecretHash = HashUtils.Sha1Hex(plaintextToken);
        var stored = new NewOAuthGrant(
            ClientEntityId: null,
            subjectId,
            OAuthGrantTypes.Direct,
            normalizedScopes,
            label,
            TokenHash: HashUtils.Sha256Hex(plaintextToken),
            LegacySecretHash: legacySecretHash,
            expiresAt,
            limitTo24Hours,
            LegacyTokenDigest: legacyDigest,
            Id: newGrantId,
            RoleNames: roleNames,
            Notes: notes);
        var grantId = await unit.CommitAsync(async token =>
        {
            var id = maker is null
                ? await grants.CreateAsync(stored, token)
                : await grants.CreateMadeAsync(stored, maker, token);
            await unit.Context.SaveChangesAsync(token);
            return id;
        }, grants.LandedAsync, ct: ct);
        var grant = await grants.GetAsync(grantId, ct)
            ?? throw new InvalidOperationException($"Grant {grantId} is not readable on the unit that created it.");

        _logger.LogInformation(
            "DirectGrantAudit: {Event} grant_id={GrantId} subject_id={SubjectId} scopes={Scopes}",
            "direct_grant_created", grant.Id, subjectId, string.Join(" ", normalizedScopes));

        await _auditService.LogAsync(
            actor is null ? AuthAuditEventType.TokenIssued : AuthAuditEventType.PlatformAdminGrantIssued,
            subjectId, success: true,
            ipAddress: ipAddress,
            userAgent: userAgent,
            detailsJson: JsonSerializer.Serialize(new { method = "direct_grant", grant_id = grant.Id }),
            actor: actor,
            tenantId: unit.Context.TenantIdOrNull);

        return DirectGrantCreationResult.Created(new CreateDirectGrantResponse
        {
            Id = grant.Id,
            Token = plaintextToken,
            Label = grant.Label!,
            Scopes = normalizedScopes,
            CreatedAt = grant.CreatedAt,
            ExpiresAt = grant.ExpiresAt,
            LimitTo24Hours = grant.LimitTo24Hours,
        });
    }

    /// <inheritdoc />
    public async Task<List<DirectGrantDto>> ListAsync(
        Guid? pinnedTenantId, Guid? subjectId, CancellationToken ct = default)
    {
        await using var unit = await OpenAsync(pinnedTenantId, ct);
        var grants = await new OAuthGrantRepository(unit).ListDirectAsync(subjectId, liveAt: null, ct);

        return grants.Select(g => new DirectGrantDto
        {
            Id = g.Id,
            SubjectId = g.SubjectId,
            Label = g.Label ?? string.Empty,
            Scopes = Scope.ForDisplay(g.Scopes, OAuthGrantTypes.Direct),
            CreatedAt = g.CreatedAt,
            ExpiresAt = g.ExpiresAt,
            LastUsedAt = g.LastUsedAt,
            IsLegacy = g.IsMigrated,
            LimitTo24Hours = g.LimitTo24Hours,
        }).ToList();
    }

    /// <inheritdoc />
    public async Task<bool> RevokeAsync(
        Guid? pinnedTenantId,
        Guid grantId,
        Guid? subjectId,
        string? ipAddress,
        string? userAgent,
        AuthAuditActor? actor = null,
        CancellationToken ct = default)
    {
        await using var unit = await OpenAsync(pinnedTenantId, ct);
        var grant = await new OAuthGrantRepository(unit).GetAsync(grantId, ct);

        if (grant == null
            || grant.GrantType != OAuthGrantTypes.Direct
            || (subjectId != null && grant.SubjectId != subjectId.Value))
        {
            return false;
        }

        if (grant.IsRevoked)
        {
            return true;
        }

        var outcome = await unit.CommitAsync(
            async token =>
            {
                var staged = await _grantRevocation.StageAsync(unit, grant, _time.GetUtcNow().UtcDateTime, token);
                await unit.Context.SaveChangesAsync(token);
                return staged;
            },
            ct: ct);

        _logger.LogInformation(
            "DirectGrantAudit: {Event} grant_id={GrantId} subject_id={SubjectId} revoked_devices={DeviceCount}",
            "direct_grant_revoked", grantId, grant.SubjectId, outcome.RemovedDeviceCount);

        await _auditService.LogAsync(
            actor is null ? AuthAuditEventType.TokenRevoked : AuthAuditEventType.PlatformAdminGrantRevoked,
            grant.SubjectId, success: true,
            ipAddress: ipAddress,
            userAgent: userAgent,
            detailsJson: JsonSerializer.Serialize(new { grant_id = grantId }),
            actor: actor,
            tenantId: unit.Context.TenantIdOrNull);

        return true;
    }

    /// <inheritdoc />
    public async Task<bool> KeepDeviceCredentialAsync(
        Guid grantId, Guid keeperSubjectId, bool keeperReadAsMember, CancellationToken ct = default)
    {
        await using var unit = await DbUnitOfWork.OpenAsync(_contexts, ct);
        var grants = new OAuthGrantRepository(unit);
        return await unit.CommitJudgedByCommitAsync(async token =>
        {
            await MemberCreations.LockKeeperAsync(unit, keeperSubjectId, keeperReadAsMember, _time.GetUtcNow().UtcDateTime, token);
            var kept = await grants.KeepDeviceCredentialAsync(grantId, token);
            await unit.Context.SaveChangesAsync(token);
            return kept;
        }, standsWithoutCheck: kept => !kept, ct);
    }

    private static string Base64UrlEncode(byte[] bytes)
    {
        return Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }
}
