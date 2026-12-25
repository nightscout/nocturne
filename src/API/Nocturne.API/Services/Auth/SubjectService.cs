using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Authorization;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.API.Services.Auth;

/// <summary>
/// Service for managing authentication <see cref="Subject"/>s — creation, lookup, role assignment
/// and the rules around a subject's sign-in factors — over <see cref="ISubjectRepository"/>.
/// The repository writes the audit row of a credential that is linked or removed, and of a deleted subject, in the
/// commit of the change; the other audited operations go through <see cref="IAuthAuditService"/>.
/// </summary>
/// <seealso cref="ISubjectService"/>
/// <seealso cref="IAuthAuditService"/>
/// <seealso cref="OAuthTokenService"/>
/// <seealso cref="RoleService"/>
public class SubjectService : ISubjectService
{
    private readonly ISubjectRepository _subjects;
    private readonly IAuthAuditService _auditService;
    private readonly IRecoveryCodeService _recoveryCodeService;
    private readonly IOidcProviderGrantService _providerGrants;
    private readonly ILogger<SubjectService> _logger;
    private readonly TimeProvider _time;
    private readonly IEmailConfirmedNotifier _emailConfirmed;

    /// <param name="subjects">Repository for the stored subjects, their roles and their OIDC identities.</param>
    /// <param name="auditService">Service for recording audit events on authentication actions.</param>
    /// <param name="recoveryCodeService">Service for counting the subject's unused recovery codes.</param>
    /// <param name="providerGrants">Revokes the grants a provider holds for an identity that is removed.</param>
    /// <param name="logger">Logger for subject and role changes.</param>
    /// <param name="time">Clock for every timestamp the service stamps.</param>
    /// <param name="emailConfirmed">Tells the operator when a provider assertion confirms the member's address.</param>
    public SubjectService(
        ISubjectRepository subjects,
        IAuthAuditService auditService,
        IRecoveryCodeService recoveryCodeService,
        IOidcProviderGrantService providerGrants,
        ILogger<SubjectService> logger,
        TimeProvider time,
        IEmailConfirmedNotifier emailConfirmed
    )
    {
        _subjects = subjects ?? throw new ArgumentNullException(nameof(subjects));
        _auditService = auditService;
        _recoveryCodeService = recoveryCodeService;
        _providerGrants = providerGrants;
        _logger = logger;
        _time = time;
        _emailConfirmed = emailConfirmed;
    }

    /// <inheritdoc />
    public async Task<Subject?> GetSubjectByIdAsync(Guid subjectId)
    {
        var record = await _subjects.GetAsync(subjectId, CancellationToken.None);
        return record is null ? null : MapToModel(record);
    }

    /// <inheritdoc />
    public async Task<Subject?> FindFromOidcAsync(string oidcSubjectId, string issuer)
    {
        var match = await _subjects.FindByOidcIdentityAsync(oidcSubjectId, issuer, CancellationToken.None);
        return match is null ? null : MapToModel(match.Subject);
    }

    /// <inheritdoc />
    public async Task<Guid?> FindOidcIdentityIdAsync(Guid subjectId, string oidcSubjectId, string issuer)
    {
        var match = await _subjects.FindByOidcIdentityAsync(oidcSubjectId, issuer, CancellationToken.None);
        return match?.Subject.Id == subjectId ? match.Identity.Id : null;
    }

    /// <inheritdoc />
    public async Task<Subject> FindOrCreateFromOidcAsync(
        Guid providerId,
        string oidcSubjectId,
        string issuer,
        string? email = null,
        bool emailVerified = false,
        string? name = null,
        IEnumerable<string>? defaultRoles = null,
        OidcAccountName? accountName = null,
        string? upstreamProvider = null
    )
    {
        var verifiedEmail = emailVerified && !string.IsNullOrEmpty(email) ? email : null;
        var now = _time.GetUtcNow().UtcDateTime;

        var match = await _subjects.FindByOidcIdentityAsync(oidcSubjectId, issuer, CancellationToken.None);
        if (match is not null)
        {
            var existing = match.Subject;
            await _subjects.TouchOidcIdentityAsync(match.Identity.Id, now, email: null, accountName, CancellationToken.None);

            if (!string.IsNullOrEmpty(name) && existing.Name != name)
            {
                await _subjects.UpdateAsync(existing.Id, new SubjectEdit(Name: name), CancellationToken.None);
                existing = existing with { Name = name };
            }

            _logger.LogDebug("Found existing subject {SubjectId} for an OIDC identity", existing.Id);
            return MapToModel(existing);
        }

        var (subjectId, winner) = await StoreOidcIdentityAsync(
            oidcSubjectId,
            issuer,
            () => _subjects.CreateAsync(
                new NewSubject(
                    Name: name ?? email ?? oidcSubjectId,
                    Email: verifiedEmail,
                    RoleNames: defaultRoles?.ToList(),
                    OidcIdentity: new NewOidcLink(providerId, oidcSubjectId, issuer, email, now, accountName, upstreamProvider),
                    EmailConfirmedAt: verifiedEmail is null ? null : now),
                CancellationToken.None));
        if (winner is not null)
            return MapToModel(winner.Subject);

        _logger.LogInformation("Created new subject {SubjectId} for an OIDC identity", subjectId);
        return MapToModel((await _subjects.GetAsync(subjectId, CancellationToken.None))!);
    }

    /// <inheritdoc />
    public async Task<SubjectCreationResult> CreateSubjectAsync(Subject subject)
    {
        var subjectId = await _subjects.CreateAsync(
            new NewSubject(
                Name: subject.Name,
                Email: subject.Email,
                Notes: subject.Notes,
                IsActive: subject.IsActive,
                Id: subject.Id == Guid.Empty ? null : subject.Id,
                RoleNames: subject.Roles.Select(role => role.Name).ToList()),
            CancellationToken.None);

        var created = (await _subjects.GetAsync(subjectId, CancellationToken.None))!;

        _logger.LogInformation("Created subject {SubjectId}", created.Id);

        await _auditService.LogAsync(AuthAuditEventType.SubjectCreated, created.Id, success: true,
            detailsJson: JsonSerializer.Serialize(new { name = created.Name }));

        return new SubjectCreationResult
        {
            Subject = MapToModel(created),
        };
    }

    /// <inheritdoc />
    public async Task<Subject?> UpdateSubjectAsync(Subject subject)
    {
        var updated = await _subjects.UpdateProfileAsync(
            subject.Id,
            new SubjectProfile(subject.Name, subject.Email, subject.Notes),
            CancellationToken.None);

        if (updated is null)
        {
            return null;
        }

        _logger.LogInformation("Updated subject {SubjectId}", updated.Id);

        await _auditService.LogAsync(AuthAuditEventType.SubjectUpdated, updated.Id, success: true,
            detailsJson: JsonSerializer.Serialize(new { name = updated.Name }));

        return MapToModel(updated);
    }

    /// <inheritdoc />
    public async Task<bool> ActivateSubjectAsync(Guid subjectId) =>
        await _subjects.UpdateAsync(subjectId, new SubjectEdit(IsActive: true), CancellationToken.None)
            is SubjectChange.Changed;

    /// <inheritdoc />
    public Task<SubjectChange> DeactivateSubjectAsync(Guid subjectId) =>
        _subjects.UpdateAsync(subjectId, new SubjectEdit(IsActive: false), CancellationToken.None);

    /// <inheritdoc />
    public async Task<List<string>> GetSubjectRolesAsync(Guid subjectId) =>
        (await _subjects.GetRolesAsync(subjectId, CancellationToken.None)).Select(role => role.Name).ToList();

    /// <inheritdoc />
    public async Task<List<string>> GetSubjectPermissionsAsync(Guid subjectId)
    {
        var roles = await _subjects.GetRolesAsync(subjectId, CancellationToken.None);

        var permissions = new HashSet<string>();
        foreach (var role in roles)
        {
            foreach (var permission in role.Permissions)
            {
                permissions.Add(permission);
            }
        }

        return permissions.ToList();
    }

    /// <inheritdoc />
    public async Task<bool> AssignRoleAsync(
        Guid subjectId,
        string roleName,
        Guid? assignedBy = null
    )
    {
        var outcome = await _subjects.AssignRoleAsync(subjectId, roleName, assignedBy, _time.GetUtcNow().UtcDateTime, CancellationToken.None);
        switch (outcome)
        {
            case RoleAssignment.RoleNotFound:
                _logger.LogWarning(
                    "Role {RoleName} not found when assigning to subject {SubjectId}",
                    roleName,
                    subjectId
                );
                return false;
            case RoleAssignment.AlreadyAssigned:
                return false;
        }

        _logger.LogInformation(
            "Assigned role {RoleName} to subject {SubjectId}",
            roleName,
            subjectId
        );

        await _auditService.LogGlobalRoleChangeAsync(AuthAuditEventType.RoleAssigned, subjectId, roleName,
            assignedBy is null ? null : new AuthAuditActor(assignedBy, null));

        return true;
    }

    /// <inheritdoc />
    public async Task<bool> RemoveRoleAsync(Guid subjectId, string roleName)
    {
        if (!await _subjects.RemoveRoleAsync(subjectId, roleName, CancellationToken.None))
        {
            return false;
        }

        _logger.LogInformation(
            "Removed role {RoleName} from subject {SubjectId}",
            roleName,
            subjectId
        );

        await _auditService.LogGlobalRoleChangeAsync(AuthAuditEventType.RoleRemoved, subjectId, roleName);

        return true;
    }

    /// <inheritdoc />
    public async Task<bool> HasPermissionAsync(Guid subjectId, string permission)
    {
        var permissions = await GetSubjectPermissionsAsync(subjectId);

        // Check for admin permission
        if (permissions.Contains("*"))
            return true;

        // Check exact match
        if (permissions.Contains(permission))
            return true;

        // Check hierarchical wildcards
        var parts = permission.Split(':');
        for (int i = 1; i <= parts.Length; i++)
        {
            var wildcardPermission = string.Join(":", parts.Take(i)) + ":*";
            if (permissions.Contains(wildcardPermission))
                return true;
        }

        // Check *:*:action pattern
        if (parts.Length >= 3)
        {
            var actionWildcard = $"*:*:{parts[^1]}";
            if (permissions.Contains(actionWildcard))
                return true;
        }

        return false;
    }

    /// <inheritdoc />
    public async Task<Subject?> InitializePublicSubjectAsync()
    {
        var existing = await _subjects.FindSystemSubjectAsync(PublicSubjectFilter.PublicSubjectName, CancellationToken.None);
        if (existing != null)
        {
            _logger.LogDebug("Public subject already exists");
            return MapToModel(existing);
        }

        var subjectId = await _subjects.CreateAsync(
            new NewSubject(
                Name: PublicSubjectFilter.PublicSubjectName,
                Notes: "Represents unauthenticated access. Assign roles to control what the public can see.",
                IsSystemSubject: true),
            CancellationToken.None);

        await AssignRoleAsync(subjectId, "public");

        _logger.LogInformation("Created system Public subject for unauthenticated access");

        return MapToModel((await _subjects.GetAsync(subjectId, CancellationToken.None))!);
    }

    /// <inheritdoc />
    public Task UpdateLastLoginAsync(Guid subjectId) =>
        _subjects.UpdateAsync(subjectId, new SubjectEdit(LastLoginAt: _time.GetUtcNow().UtcDateTime), CancellationToken.None);

    /// <inheritdoc />
    public Task<IReadOnlyList<SubjectOidcIdentity>> GetLinkedOidcIdentitiesAsync(Guid subjectId) =>
        _subjects.GetOidcIdentitiesAsync(subjectId, CancellationToken.None);

    /// <inheritdoc />
    public async Task<(OidcLinkOutcome Outcome, Guid? IdentityId)> AttachOidcIdentityAsync(
        Guid subjectId, Guid providerId, string oidcSubjectId, string issuer, string? email,
        bool emailVerified, OidcAccountName? accountName = null, string? upstreamProvider = null,
        OidcLinkAudit? audit = null)
    {
        issuer = OidcIssuer.Stored(issuer);
        var existing = await _subjects.FindByOidcIdentityAsync(oidcSubjectId, issuer, CancellationToken.None);
        if (existing is null)
        {
            var (identityId, winner) = await StoreOidcIdentityAsync(
                oidcSubjectId,
                issuer,
                () => _subjects.AddOidcIdentityAsync(
                    new NewSubjectOidcIdentity(
                        subjectId, providerId, oidcSubjectId, issuer, email, _time.GetUtcNow().UtcDateTime, accountName, upstreamProvider),
                    CancellationToken.None,
                    audit));
            if (winner is null)
            {
                await ConfirmAssertedEmailAsync(subjectId, email, emailVerified);
                return (OidcLinkOutcome.Created, identityId);
            }
            existing = winner;
        }

        if (existing.Identity.SubjectId != subjectId)
            return (OidcLinkOutcome.AlreadyLinkedToOther, null);

        await _subjects.TouchOidcIdentityAsync(existing.Identity.Id, _time.GetUtcNow().UtcDateTime, email, accountName, CancellationToken.None);
        await ConfirmAssertedEmailAsync(subjectId, email, emailVerified);
        return (OidcLinkOutcome.AlreadyLinkedToSelf, existing.Identity.Id);
    }

    /// <inheritdoc />
    public async Task<OidcLinkOutcome?> AttachSetupOwnerOidcIdentityAsync(
        Guid tenantId, Guid subjectId, Guid providerId, string oidcSubjectId, string issuer, string? email,
        bool emailVerified, OidcAccountName? accountName = null)
    {
        var existing = await _subjects.FindByOidcIdentityAsync(oidcSubjectId, issuer, CancellationToken.None);
        if (existing is null)
        {
            var (identityId, winner) = await StoreOidcIdentityAsync(
                oidcSubjectId,
                issuer,
                () => _subjects.AddSetupOwnerOidcIdentityAsync(
                    tenantId,
                    new NewSubjectOidcIdentity(subjectId, providerId, oidcSubjectId, issuer, email, _time.GetUtcNow().UtcDateTime, accountName),
                    CancellationToken.None));
            if (winner is null)
            {
                if (identityId is null)
                    return null;

                await ConfirmAssertedEmailAsync(subjectId, email, emailVerified);
                return OidcLinkOutcome.Created;
            }
            existing = winner;
        }

        return existing.Identity.SubjectId == subjectId ? null : OidcLinkOutcome.AlreadyLinkedToOther;
    }

    /// <inheritdoc />
    public async Task<Guid?> AdoptForSetupAsync(Guid createdSubjectId, string oidcSubjectId, string issuer, string tenantSlug)
    {
        var match = await _subjects.FindByOidcIdentityAsync(oidcSubjectId, issuer, CancellationToken.None);
        if (match is null
            || !await _subjects.AdoptForSetupAsync(
                createdSubjectId, match.Subject.Id, match.Identity.Id, tenantSlug, CancellationToken.None))
            return null;

        _logger.LogInformation(
            "Setup adopted subject {SubjectId} in place of {CreatedSubjectId}", match.Subject.Id, createdSubjectId);
        return match.Subject.Id;
    }

    /// <inheritdoc />
    public async Task<Guid?> TakeUnclaimedOidcIdentityAsync(
        Guid subjectId, string oidcSubjectId, string issuer, string? email, bool emailVerified,
        OidcLinkAudit? audit = null)
    {
        var match = await _subjects.FindByOidcIdentityAsync(oidcSubjectId, issuer, CancellationToken.None);
        if (match is null
            || await _subjects.TakeUnclaimedOidcIdentityAsync(match.Identity.Id, subjectId, email, CancellationToken.None, audit)
                is not { } identityId)
            return null;

        _logger.LogInformation(
            "Subject {SubjectId} took an identity from unclaimed subject {UnclaimedSubjectId}, which was deleted",
            subjectId, match.Subject.Id);
        await ConfirmAssertedEmailAsync(subjectId, email, emailVerified);
        return identityId;
    }

    /// <summary>
    /// Runs <paramref name="store"/>, which inserts the identity <paramref name="oidcSubjectId"/> at
    /// <paramref name="issuer"/> after a read found none. A unique violation means a concurrent write
    /// stored that identity first: the identity is read again and its holder is the winner, with
    /// <c>default</c> for what the store would have returned.
    /// </summary>
    /// <exception cref="DbUpdateException">
    /// The store failed for any other reason, or the violation names no stored identity.
    /// </exception>
    private async Task<(T Stored, OidcIdentityMatch? Winner)> StoreOidcIdentityAsync<T>(
        string oidcSubjectId, string issuer, Func<Task<T>> store)
    {
        try
        {
            return (await store(), null);
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            var winner = await _subjects.FindByOidcIdentityAsync(oidcSubjectId, issuer, CancellationToken.None);
            if (winner is null)
                throw;

            _logger.LogDebug(ex, "A concurrent write stored an OIDC identity for subject {SubjectId} first", winner.Subject.Id);
            return (default!, winner);
        }
    }

    /// <summary>
    /// Confirms the subject's address when the provider asserted <paramref name="email"/> as
    /// verified and it is the address the subject holds. Linking never changes the address, and an
    /// unverified assertion confirms nothing.
    /// </summary>
    private Task ConfirmAssertedEmailAsync(Guid subjectId, string? email, bool emailVerified) =>
        ConfirmVerifiedEmailAsync(subjectId, email, emailVerified, EmailReplacement.None);

    /// <inheritdoc />
    public Task AdoptSignInEmailAsync(Guid subjectId, string? email, bool emailVerified) =>
        ConfirmVerifiedEmailAsync(subjectId, email, emailVerified, EmailReplacement.Empty);

    /// <summary>
    /// Writes a provider's verified assertion as far as <paramref name="replace"/> allows, and tells
    /// the operator when it is what confirmed the address.
    /// </summary>
    private async Task ConfirmVerifiedEmailAsync(Guid subjectId, string? email, bool emailVerified, EmailReplacement replace)
    {
        if (!emailVerified || string.IsNullOrWhiteSpace(email))
            return;

        if (await _subjects.SetConfirmedEmailAsync(
                subjectId, email, _time.GetUtcNow().UtcDateTime, replace, CancellationToken.None)
            is EmailConfirmation.Confirmed { JustNow: true })
            _ = _emailConfirmed.NotifyAsync(subjectId);
    }

    /// <inheritdoc />
    public Task<EmailConfirmation> ConfirmEmailAsync(Guid subjectId, string email) =>
        _subjects.ConfirmEmailAsync(subjectId, email, _time.GetUtcNow().UtcDateTime, CancellationToken.None);

    /// <inheritdoc />
    public Task<EmailConfirmation> SetEmailForOperatorAsync(Guid subjectId, string email) =>
        _subjects.SetConfirmedEmailAsync(
            subjectId, email, _time.GetUtcNow().UtcDateTime, EmailReplacement.Any, CancellationToken.None);

    /// <inheritdoc />
    public async Task<SubjectOidcIdentity?> GetMostRecentlyUsedIdentityAsync(Guid subjectId) =>
        (await _subjects.GetOidcIdentitiesAsync(subjectId, CancellationToken.None))
            .OrderByDescending(identity => identity.LastUsedAt ?? identity.LinkedAt)
            .FirstOrDefault();

    /// <inheritdoc />
    public async Task<FactorRemovalResult> TryRemoveOidcIdentityAsync(
        Guid subjectId, Guid identityId, Guid? auditTenantId = null)
    {
        var providerGrants = await _providerGrants.CaptureAsync(subjectId, identityId);

        var result = await _subjects.TryRemoveFactorAsync(
            subjectId, new SignInFactor.OidcIdentity(identityId), CancellationToken.None, auditTenantId);

        if (result == FactorRemovalResult.Removed)
            await _providerGrants.RevokeAsync(providerGrants);

        return result;
    }

    /// <inheritdoc />
    public Task<FactorRemovalResult> TryRemovePasskeyCredentialAsync(
        Guid subjectId, Guid credentialId, Guid? auditTenantId = null) =>
        _subjects.TryRemoveFactorAsync(
            subjectId, new SignInFactor.Passkey(credentialId), CancellationToken.None, auditTenantId);

    /// <inheritdoc />
    public Task<RelayPasskeyStanding> GetRelayPasskeyStandingAsync(Guid subjectId) =>
        _subjects.GetRelayPasskeyStandingAsync(subjectId, CancellationToken.None);

    /// <inheritdoc />
    public Task<IReadOnlyList<string?>> ListWorkingRelayUpstreamsAsync() =>
        _subjects.ListWorkingRelayUpstreamsAsync(CancellationToken.None);

    /// <inheritdoc />
    public Task<int> CountPrimaryAuthFactorsAsync(Guid subjectId) =>
        _subjects.CountPrimaryAuthFactorsAsync(subjectId, CancellationToken.None);

    /// <inheritdoc />
    public async Task<bool> HasSingleSignInMethodAsync(Guid subjectId)
    {
        if (await CountPrimaryAuthFactorsAsync(subjectId) != 1)
        {
            return false;
        }

        return await _recoveryCodeService.GetRemainingCountAsync(subjectId) == 0;
    }

    /// <inheritdoc />
    public Task UpdateOidcIdentityLastUsedAsync(Guid identityId) =>
        _subjects.TouchOidcIdentityAsync(identityId, _time.GetUtcNow().UtcDateTime, email: null, accountName: null, CancellationToken.None);

    private static Subject MapToModel(SubjectRecord record)
    {
        var subject = new Subject
        {
            Id = record.Id,
            Name = record.Name,
            Email = record.Email,
            IsActive = record.IsActive,
            IsSystemSubject = record.IsSystemSubject,
            Kind = record.Kind,
            IsPlatformAdmin = record.IsPlatformAdmin,
            CreatedAt = record.CreatedAt,
            LastLoginAt = record.LastLoginAt,
            Notes = record.Notes,
            PreferredLanguage = record.PreferredLanguage,
            Preferences = record.Preferences,
            AvatarUrl = record.AvatarUrl,
            Roles = record.Roles.ToList(),
            Permissions = record.Roles.SelectMany(role => role.Permissions).Distinct().ToList(),
        };

        // Every subject is a person: a device or service credential is a direct grant, not a
        // subject, so nothing here can distinguish one.
        subject.Type = SubjectType.User;
        return subject;
    }
}
