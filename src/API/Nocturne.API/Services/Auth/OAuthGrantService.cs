using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Auth;

/// <summary>
/// Manages OAuth 2.0 authorisation grants stored in the database, including creation,
/// scope merging, revocation, and cascade-revocation of associated refresh tokens.
/// </summary>
/// <seealso cref="IOAuthGrantService"/>
/// <seealso cref="IOAuthClientService"/>
public class OAuthGrantService : IOAuthGrantService
{
    private readonly INocturneDbContextFactory _contexts;
    private readonly IOAuthGrantRepository _grants;
    private readonly IOAuthClientService _clientService;
    private readonly GrantRevocationService _grantRevocation;
    private readonly GrantConsentService _consent;
    private readonly TimeProvider _time;
    private readonly ILogger<OAuthGrantService> _logger;

    /// <summary>
    /// Initialises a new <see cref="OAuthGrantService"/>.
    /// </summary>
    /// <param name="contexts">Opens the unit of work a consent or a revoke runs on.</param>
    /// <param name="grants">The stored grants. <see cref="FindLiveGrantAsync"/> pins the token's
    /// tenant rather than reading its scope's: it runs inside the authentication handlers, which may
    /// hold a scope with no tenant resolved.</param>
    /// <param name="clientService">Used to resolve client metadata (currently unused in this implementation).</param>
    /// <param name="grantRevocation">Applies the consequences of a revoke.</param>
    /// <param name="consent">Writes the grant a consent creates or widens.</param>
    /// <param name="time">The clock a grant's expiry is judged against.</param>
    /// <param name="logger">Logger instance.</param>
    public OAuthGrantService(
        INocturneDbContextFactory contexts,
        IOAuthGrantRepository grants,
        IOAuthClientService clientService,
        GrantRevocationService grantRevocation,
        GrantConsentService consent,
        TimeProvider time,
        ILogger<OAuthGrantService> logger)
    {
        _time = time;
        _contexts = contexts;
        _grants = grants;
        _clientService = clientService;
        _grantRevocation = grantRevocation;
        _consent = consent;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<OAuthGrantInfo?> CreateOrUpdateGrantAsync(
        Guid clientEntityId,
        Guid subjectId,
        IEnumerable<string> scopes,
        bool limitTo24Hours = false,
        CancellationToken ct = default)
    {
        await using var unit = await DbUnitOfWork.OpenAsync(_contexts, ct);
        StagedGrantConsent? consent = null;
        await unit.CommitAsync(
            async token => consent = await _consent.StageAsync(
                unit, clientEntityId, subjectId, scopes, limitTo24Hours, ct: token),
            ct);

        if (consent is null)
            return null;

        _consent.LogCommitted(consent);
        return consent.Grant;
    }

    /// <inheritdoc />
    public async Task<OAuthGrantInfo?> GetActiveGrantAsync(
        Guid clientEntityId,
        Guid subjectId,
        CancellationToken ct = default)
    {
        var grant = await _grants.FindActiveAsync(clientEntityId, subjectId, ct);
        return grant == null ? null : OAuthGrantMapper.ToInfo(grant);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<OAuthGrantInfo>> GetOwnAppGrantsAsync(
        Guid subjectId,
        CancellationToken ct = default)
    {
        var grants = await _grants.GetActiveForSubjectAsync(subjectId, ct);
        return grants.Where(IsLiveApp).Select(OAuthGrantMapper.ToInfo).ToList();
    }

    private static bool IsLiveApp(OAuthGrantRecord grant) =>
        grant is { IsRevoked: false, GrantType: OAuthGrantTypes.App };

    private async Task<OAuthGrantRecord?> FindOwnAppGrantAsync(
        Guid grantId, Guid ownerSubjectId, CancellationToken ct)
    {
        var grant = await _grants.FindOfSubjectAsync(grantId, ownerSubjectId, ct);
        return grant is not null && IsLiveApp(grant) ? grant : null;
    }

    /// <inheritdoc />
    public async Task RevokeGrantAsync(Guid grantId, CancellationToken ct = default)
    {
        await using var unit = await DbUnitOfWork.OpenAsync(_contexts, ct);
        var grant = await new OAuthGrantRepository(unit).GetAsync(grantId, ct);

        if (grant == null)
        {
            _logger.LogWarning("Attempted to revoke non-existent OAuth grant {GrantId}", grantId);
            return;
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
            "OAuthAudit: {Event} grant_id={GrantId} subject_id={SubjectId} revoked_tokens={TokenCount} revoked_devices={DeviceCount}",
            "grant_revoked", grantId, grant.SubjectId, outcome.RevokedRefreshTokenCount, outcome.RemovedDeviceCount);
    }

    /// <inheritdoc />
    public async Task<OAuthGrantInfo?> RevokeOwnAppGrantAsync(
        Guid grantId,
        Guid ownerSubjectId,
        CancellationToken ct = default)
    {
        var grant = await FindOwnAppGrantAsync(grantId, ownerSubjectId, ct);
        if (grant is null)
            return null;

        await RevokeGrantAsync(grantId, ct);
        return OAuthGrantMapper.ToInfo(grant);
    }

    /// <inheritdoc />
    public async Task<OAuthGrantState?> FindLiveGrantAsync(
        Guid grantId,
        Guid tenantId,
        CancellationToken ct = default)
    {
        var state = await _grants.GetStateAsync(tenantId, grantId, ct);

        // No row means the grant was deleted, belongs to another tenant, or never existed.
        return state?.IsLiveAt(_time.GetUtcNow().UtcDateTime) == true ? state : null;
    }

    /// <inheritdoc />
    public Task UpdateLastUsedAsync(
        Guid grantId,
        string? ipAddress,
        string? userAgent,
        CancellationToken ct = default) =>
        _grants.RecordUseAsync(grantId, _time.GetUtcNow().UtcDateTime, new GrantPresentation(ipAddress, userAgent), ct);

    /// <inheritdoc />
    public async Task<OAuthGrantInfo?> UpdateOwnAppGrantAsync(
        Guid grantId,
        Guid ownerSubjectId,
        IReadOnlySet<string> ownCredential,
        string? label = null,
        IEnumerable<string>? scopes = null,
        CancellationToken ct = default)
    {
        var grant = await FindOwnAppGrantAsync(grantId, ownerSubjectId, ct);

        if (grant == null)
            return null;

        if (Scope.ValidateDelegation(scopes, ownCredential) is { } exceedsOwner)
            throw new GrantCeilingViolationException(exceedsOwner);

        var validatedScopes = scopes is null
            ? null
            : Scope.ValidateGrantScopes(scopes, grant.GrantType);

        // A grant with no scopes authorizes nothing, and the tokens it mints carry no scope claim
        // to mark them as delegated.
        if (validatedScopes is { Count: 0 })
        {
            throw new InputRefusedException("A grant needs at least one scope.");
        }

        await using var unit = await DbUnitOfWork.OpenAsync(_contexts, ct);
        var updated = await new OAuthGrantRepository(unit).UpdateAsync(grant.Id, new OAuthGrantEdit(label, validatedScopes), ct)
            ?? throw new InvalidOperationException($"Grant {grant.Id} vanished while it was edited.");
        // The unused codes of a narrowed grant expire with the change.
        if (validatedScopes is not null && grant.Scopes.Any(held => !Scope.Satisfies(validatedScopes, held)))
            await new OAuthTokenRepository(unit).ExpireUnusedCodesOfGrantsAsync([grant.Id], _time.GetUtcNow().UtcDateTime, ct);
        await unit.CommitAsync(token => unit.Context.SaveChangesAsync(token), ct);

        _logger.LogInformation(
            "OAuthAudit: {Event} grant_id={GrantId} subject_id={SubjectId}",
            "grant_modified", grantId, ownerSubjectId);

        return OAuthGrantMapper.ToInfo(updated);
    }
}
