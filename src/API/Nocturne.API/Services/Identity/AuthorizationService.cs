using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.IdentityModel.Tokens;
using Nocturne.API.Authorization;
using Nocturne.API.Services.Auth;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Extensions;
using AuthRole = Nocturne.Core.Models.Authorization.Role;
using CredentialMaker = Nocturne.Core.Models.Authorization.CredentialMaker;
using AuthSubject = Nocturne.Core.Models.Authorization.Subject;
using DirectGrantLookup = Nocturne.Core.Models.Authorization.DirectGrantLookup;
using OAuthGrantEdit = Nocturne.Core.Models.Authorization.OAuthGrantEdit;
using OAuthGrantRecord = Nocturne.Core.Models.Authorization.OAuthGrantRecord;
using OAuthGrantTypes = Nocturne.Core.Models.Authorization.OAuthGrantTypes;
using GrantCeilingViolation = Nocturne.Core.Models.Authorization.GrantCeilingViolation;
using GrantCeilingViolationException = Nocturne.Core.Models.Authorization.GrantCeilingViolationException;
using InputRefusedException = Nocturne.Core.Models.InputRefusedException;
using Scope = Nocturne.Core.Models.Authorization.Scope;
using ScopeTranslator = Nocturne.Core.Models.Authorization.ScopeTranslator;

namespace Nocturne.API.Services.Identity;

/// <summary>
/// Handles authorisation operations including JWT generation from access tokens and permission
/// management via a trie-based lookup for wildcard permission matching.
/// </summary>
/// <seealso cref="IAuthorizationService"/>
/// <seealso cref="IJwtService"/>
/// <seealso cref="ISubjectService"/>
public class AuthorizationService : IAuthorizationService, IDisposable
{
    private readonly IConfiguration _configuration;
    private readonly ILogger<AuthorizationService> _logger;
    private readonly ISubjectService _subjectService;
    private readonly IRoleService _roleService;
    private readonly IDirectGrantService _directGrantService;
    private readonly IOAuthGrantRepository _grants;
    private readonly IJwtService _jwtService;
    private readonly ISubjectRepository _subjects;
    private readonly ICategoryReadContext _categoryReadContext;
    private readonly TimeProvider _time;
    private readonly PermissionTrie _permissionTrie;
    private readonly Dictionary<string, Permission> _seenPermissions = new();
    private readonly object _permissionsLock = new();

    private bool _disposed;

    /// <summary>
    /// Lifetime of JWTs minted by the token-exchange endpoint (1 hour for legacy
    /// Nightscout compatibility; the response's Exp field reports the same value).
    /// </summary>
    private static readonly TimeSpan ExchangedJwtLifetime = TimeSpan.FromHours(1);

    public AuthorizationService(
        IConfiguration configuration,
        ILogger<AuthorizationService> logger,
        ISubjectService subjectService,
        IRoleService roleService,
        IDirectGrantService directGrantService,
        IOAuthGrantRepository grants,
        IJwtService jwtService,
        ISubjectRepository subjects,
        ICategoryReadContext categoryReadContext,
        TimeProvider timeProvider
    )
    {
        _configuration = configuration;
        _logger = logger;
        _subjectService = subjectService;
        _roleService = roleService;
        _directGrantService = directGrantService;
        _grants = grants ?? throw new ArgumentNullException(nameof(grants));
        _jwtService = jwtService;
        _subjects = subjects ?? throw new ArgumentNullException(nameof(subjects));
        _categoryReadContext = categoryReadContext;
        _time = timeProvider;
        _permissionTrie = new PermissionTrie();

        // Initialize with common permissions
        InitializeCommonPermissions();
    }

    /// <summary>
    /// Exchange an opaque access token for a JWT.
    /// </summary>
    /// <remarks>
    /// Every opaque credential is a row in <c>oauth_grants</c>, so one lookup answers all of them.
    /// AAPS V3 exchanges its plaintext token here via <c>/api/v2/authorization/request/{token}</c>.
    /// </remarks>
    /// <param name="accessToken">Access token to exchange</param>
    /// <returns>Authorization response with JWT token</returns>
    public async Task<AuthorizationResponse?> GenerateJwtFromAccessTokenAsync(string accessToken)
    {
        _logger.LogDebug("Generating JWT for access token");
        // Nightguard sends the whole "token=..." of a token link as the path segment.
        const string linkPrefix = "token=";
        return await GenerateJwtFromDirectGrantAsync(
            accessToken.StartsWith(linkPrefix, StringComparison.Ordinal) ? accessToken[linkPrefix.Length..] : accessToken);
    }

    /// <summary>
    /// Exchange a noc_ direct-grant token for a JWT. Direct grants authorize by scope,
    /// so the minted JWT carries the grant's scopes, tenant pin and 24-hour limit rather than the
    /// subject's roles/permissions, and downstream requests authenticate through
    /// <see cref="Middleware.Handlers.OAuthAccessTokenHandler"/>.
    /// The grants are read as the request's reader, whose tenant is the one the request resolved,
    /// matching how subject lookups are tenant-scoped on this endpoint.
    /// </summary>
    private async Task<AuthorizationResponse?> GenerateJwtFromDirectGrantAsync(string accessToken)
    {
        var judgedAt = _time.GetUtcNow().UtcDateTime;

        var grant = await _grants.FindLiveDirectGrantAsync(
            new DirectGrantLookup.ByTokenHash([HashUtils.Sha256Hex(accessToken)]), judgedAt, CancellationToken.None);

        // A token of Nightscout's form is matched by digest prefix rather than by hash, the same
        // fallback DirectGrantTokenHandler takes; the prefix is validated hex, so it is safe here.
        if (grant == null
            && LegacyNightscoutToken.ExtractDigestPrefix(accessToken) is { } digestPrefix)
        {
            grant = await _grants.FindLiveDirectGrantAsync(
                new DirectGrantLookup.ByLegacyTokenDigestPrefix(digestPrefix), judgedAt, CancellationToken.None);
        }

        if (grant == null)
        {
            _logger.LogDebug("No grant matches the presented token");
            return null;
        }

        var subject = await _subjectService.GetSubjectByIdAsync(grant.SubjectId);

        if (subject == null || !subject.IsActive)
        {
            _logger.LogDebug("Subject {SubjectId} for direct grant not found or deactivated", grant.SubjectId);
            return null;
        }

        var subjectInfo = new SubjectInfo
        {
            Id = subject.Id,
            Name = subject.Name,
            Email = OwnIdentityReads.Allowed(grant.Scopes) ? subject.Email : null,
        };

        var issuedAt = _time.GetUtcNow();
        var lifetime = GrantTokenLifetime.Of(ExchangedJwtLifetime, grant.ExpiresAt, issuedAt);
        var jwt = _jwtService.GenerateAccessToken(
            subjectInfo,
            permissions: [],
            roles: [],
            scopes: grant.Scopes,
            limitTo24Hours: grant.LimitTo24Hours,
            tenantId: grant.TenantId,
            lifetime: lifetime,
            grantId: grant.Id
        );

        // Stamp last-used so grants exchanged for JWTs don't show as never used.
        // Awaited (not fire-and-forget like the auth handlers) because the request's scope is
        // gone when this method returns; failure must not block the exchange.
        try
        {
            await _grants.RecordUseAsync(grant.Id, _time.GetUtcNow().UtcDateTime, presentation: null, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to update last used metadata for grant {GrantId}", grant.Id);
        }

        return new AuthorizationResponse
        {
            Token = jwt,
            Sub = subject.Name,
            Iat = issuedAt.ToUnixTimeSeconds(),
            Exp = issuedAt.Add(lifetime).ToUnixTimeSeconds(),
            PermissionGroups = [[.. ScopeTranslator.ToPermissions(grant.Scopes).Order(StringComparer.Ordinal)]],
        };
    }

    /// <summary>
    /// Get all permissions that have been seen by the system
    /// </summary>
    /// <returns>List of permissions with usage statistics</returns>
    public async Task<PermissionsResponse> GetAllPermissionsAsync()
    {
        _logger.LogDebug("Getting all seen permissions");

        var permissions = new List<Permission>();

        lock (_permissionsLock)
        {
            permissions = _seenPermissions.Values.ToList();
        }

        var roles = await _roleService.GetAllRolesAsync();

        var now = _time.GetUtcNow().UtcDateTime;

        foreach (var role in roles)
        {
            foreach (var permission in role.Permissions)
            {
                if (!_seenPermissions.ContainsKey(permission))
                {
                    permissions.Add(
                        new Permission
                        {
                            Name = permission,
                            Count = 0,
                            FirstSeen = now,
                            LastSeen = now,
                        }
                    );
                }
            }
        }

        return new PermissionsResponse
        {
            Permissions = permissions.OrderBy(p => p.Name).ToList(),
        };
    }

    /// <summary>
    /// Get permission hierarchy structure as a trie
    /// </summary>
    /// <returns>Permission trie structure</returns>
    public async Task<PermissionTrieResponse> GetPermissionTrieAsync()
    {
        _logger.LogDebug("Building permission trie structure");

        var roles = await _roleService.GetAllRolesAsync();

        var allPermissions = new HashSet<string>();
        foreach (var role in roles)
        {
            foreach (var permission in role.Permissions)
            {
                allPermissions.Add(permission);
            }
        }

        lock (_permissionsLock)
        {
            foreach (var permission in _seenPermissions.Keys)
            {
                allPermissions.Add(permission);
            }
        }

        var trie = new PermissionTrie();
        trie.Add(allPermissions);

        var response = new PermissionTrieResponse
        {
            Root = BuildTrieNode(trie),
            Count = trie.Count,
        };

        _logger.LogDebug("Built permission trie with {Count} permissions", response.Count);
        return response;
    }

    /// <summary>
    /// Check if a permission is allowed for a subject
    /// </summary>
    /// <param name="subjectId">Subject identifier</param>
    /// <param name="permission">Permission to check</param>
    /// <returns>True if permission is granted</returns>
    public async Task<bool> CheckPermissionAsync(string subjectId, string permission)
    {
        try
        {
            _logger.LogDebug(
                "Checking permission {Permission} for subject {SubjectId}",
                permission,
                subjectId
            );

            if (!Guid.TryParse(subjectId, out var guid))
            {
                _logger.LogDebug("Invalid subject ID format: {SubjectId}", subjectId);
                return false;
            }

            return await _subjectService.HasPermissionAsync(guid, permission);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Error checking permission {Permission} for subject {SubjectId}",
                permission,
                subjectId
            );
            return false;
        }
    }

    // A Nightscout "subject" is an API token, not a person: a name, a set of roles and an access
    // token, with no way to sign in. These five methods are the Nightscout-compatible face of the
    // direct grants that store it. A subject row instead would put a device on the member list and
    // read as a locked-out account to <see cref="Infrastructure.Data.Extensions.OrphanedSubjectFilter"/>.

    /// <summary>
    /// Get all subjects
    /// </summary>
    /// <remarks>
    /// Lists the tokens <see cref="IsDeviceToken"/> admits, and no others, newest first: a client that
    /// looks for its subject by name then finds the one it made last.
    /// </remarks>
    /// <param name="tokens">Which tokens the reader may be shown; null for none.</param>
    /// <returns>List of all subjects</returns>
    public async Task<List<Subject>> GetAllSubjectsAsync(SubjectTokenCeiling? tokens)
    {
        try
        {
            _logger.LogDebug("Getting all subjects");

            // A tenant that has never issued a token holds none, and asking must not create one.
            if (await _subjects.FindDeviceSubjectAsync(CancellationToken.None) is not { } deviceSubjectId)
            {
                return [];
            }

            var grants = await _grants.ListDirectAsync(
                deviceSubjectId, _time.GetUtcNow().UtcDateTime, CancellationToken.None);
            return await MapGrantsToLegacySubjectsAsync(grants, tokens);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting all subjects");
            throw;
        }
    }

    /// <summary>
    /// Get a subject by ID
    /// </summary>
    /// <param name="id">Subject ID</param>
    /// <returns>Subject or null if not found</returns>
    public async Task<Subject?> GetSubjectByIdAsync(string id)
    {
        try
        {
            _logger.LogDebug("Getting subject by ID: {Id}", id);

            if (!Guid.TryParse(id, out var guid))
            {
                _logger.LogDebug("Invalid subject ID format: {Id}", id);
                return null;
            }

            if (await _subjects.FindDeviceSubjectAsync(CancellationToken.None) is not { } deviceSubjectId)
            {
                return null;
            }

            var grant = await _grants.GetAsync(guid, CancellationToken.None);
            return grant is null || !IsDeviceToken(grant, deviceSubjectId) ? null : MapGrantToLegacySubject(grant, digest: null);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting subject by ID: {Id}", id);
            throw;
        }
    }

    /// <summary>
    /// Create a new subject
    /// </summary>
    /// <param name="subject">Subject to create</param>
    /// <param name="maker">The member who creates it; null for a system write.</param>
    /// <param name="hashedSecret">The SHA-1 of the API secret the caller signed in with; null for any other credential.</param>
    /// <returns>Created subject, carrying its token</returns>
    public async Task<Subject> CreateSubjectAsync(Subject subject, CredentialMaker? maker, string? hashedSecret)
    {
        try
        {
            var label = subject.Name ?? "Unknown";

            var deviceSubjectId = await _subjects.EnsureDeviceSubjectAsync(CancellationToken.None);
            var roles = SentRoles(subject);
            var scopes = await ResolveScopesAsync(roles);

            // Nightscout will create a subject that holds nothing; a grant needs at least one
            // scope, so the caller has to be told rather than handed a token that refuses every
            // request. Also catches a roles list Nocturne has no translation for.
            if (scopes.Count == 0)
            {
                throw new InputRefusedException(
                    "A subject needs at least one role that maps to a Nocturne permission.");
            }

            var result = await _directGrantService.CreateNightscoutTokenAsync(
                deviceSubjectId,
                label,
                [.. scopes],
                roles,
                subject.Notes,
                // A clamped caller may not mint a token wider than itself; see
                // HttpContextExtensions.IsCallerHistoryClamped.
                limitTo24Hours: _categoryReadContext.IsHistoryClamped,
                hashedSecret,
                maker);

            if (result.Response is not { } created)
            {
                throw new InputRefusedException(result.Error ?? "The subject could not be created.");
            }

            _logger.LogDebug("Successfully created subject: {Id}", created.Id);

            return new Subject
            {
                Id = created.Id.ToString(),
                Name = created.Label,
                Notes = subject.Notes,
                Roles = roles,
                Created = created.CreatedAt,
                Modified = created.CreatedAt,
                AccessToken = created.Token,
            };
        }
        catch (Exception ex) when (ex is not MemberAccessChangedException)
        {
            _logger.LogError(ex, "Error creating subject");
            throw;
        }
    }

    /// <summary>
    /// Update an existing subject
    /// </summary>
    /// <param name="subject">Subject to update</param>
    /// <param name="tokens">Which tokens the caller may be shown, and may give more permissions; null for none.</param>
    /// <returns>Updated subject or null if not found</returns>
    /// <exception cref="GrantCeilingViolationException">
    /// The edit gives the token a scope it does not hold, and the token reads more history or lasts longer than
    /// the caller.
    /// </exception>
    public async Task<Subject?> UpdateSubjectAsync(Subject subject, SubjectTokenCeiling? tokens)
    {
        try
        {
            _logger.LogDebug("Updating subject: {Id}", subject.Id);

            if (string.IsNullOrEmpty(subject.Id) || !Guid.TryParse(subject.Id, out var guid))
            {
                _logger.LogDebug("Invalid subject ID format: {Id}", subject.Id);
                return null;
            }

            if (await _subjects.FindDeviceSubjectAsync(CancellationToken.None) is not { } deviceSubjectId)
            {
                return null;
            }

            var grant = await _grants.GetAsync(guid, CancellationToken.None);

            if (grant == null || !IsDeviceToken(grant, deviceSubjectId))
            {
                return null;
            }

            var edit = new OAuthGrantEdit(
                Label: string.IsNullOrWhiteSpace(subject.Name) ? null : subject.Name, Notes: subject.Notes);

            // An absent roles list leaves the grant's authority alone; an empty one would otherwise
            // read as "revoke every scope", which no Nightscout client means by omitting the field.
            if (SentRoles(subject) is { Count: > 0 } roles)
            {
                var scopes = await ResolveScopesAsync(roles);

                // Same refusal as the create path. Writing an empty list would answer 200 and leave
                // a token that authenticates and then 403s every request it is used for, with
                // nothing said about why.
                if (scopes.Count == 0)
                {
                    throw new InputRefusedException(
                        "A subject needs at least one role that maps to a Nocturne permission.");
                }

                var held = Scope.Normalize(grant.Scopes);
                if (scopes.Any(scope => !Scope.Satisfies(held, scope)) && !IsWithin(grant, tokens))
                {
                    throw new GrantCeilingViolationException(new GrantCeilingViolation(
                        GrantCeilingViolation.ExceedsGranter,
                        "This token reads more history or lasts longer than your own access, so you cannot add permissions to it."));
                }

                edit = edit with { Scopes = Scope.NormalizeForStorage(scopes), RoleNames = roles };
            }

            var updated = await _grants.UpdateAsync(grant.Id, edit, CancellationToken.None);

            return updated == null ? null : (await MapGrantsToLegacySubjectsAsync([updated], tokens))[0];
        }
        catch (Exception ex) when (ex is not GrantCeilingViolationException)
        {
            _logger.LogError(ex, "Error updating subject: {Id}", subject.Id);
            throw;
        }
    }

    /// <summary>
    /// Delete a subject by ID
    /// </summary>
    /// <remarks>
    /// Revokes rather than deletes: the row is the audit trail for everything the token did. Scoped
    /// to the device subject for the reason on <see cref="IsDeviceToken"/>.
    /// </remarks>
    /// <param name="id">Subject ID</param>
    /// <returns>True if deleted, false if not found</returns>
    public async Task<bool> DeleteSubjectAsync(string id)
    {
        try
        {
            _logger.LogDebug("Deleting subject: {Id}", id);

            if (!Guid.TryParse(id, out var guid))
            {
                _logger.LogDebug("Invalid subject ID format: {Id}", id);
                return false;
            }

            return await _subjects.FindDeviceSubjectAsync(CancellationToken.None) is { } deviceSubjectId
                && await _directGrantService.RevokeAsync(
                    pinnedTenantId: null, guid, deviceSubjectId, ipAddress: null, userAgent: null);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error deleting subject: {Id}", id);
            throw;
        }
    }

    /// <summary>
    /// Whether <paramref name="grant"/> is a token this API owns: a direct grant live now, issued to
    /// the tenant's device subject <paramref name="deviceSubjectId"/>, which is who it issues to.
    /// A member's own tokens are theirs to manage through <c>DirectGrantController</c>; admitting
    /// them here would put every member's credentials on an admin screen and let
    /// <see cref="DeleteSubjectAsync"/> revoke them.
    /// </summary>
    private bool IsDeviceToken(OAuthGrantRecord grant, Guid deviceSubjectId) =>
        grant.SubjectId == deviceSubjectId && grant.IsLiveDirectGrantAt(_time.GetUtcNow().UtcDateTime);

    /// <summary>The roles a client sent, without the null entries JSON lets it put in the list, which Nightscout ignores.</summary>
    private static List<string> SentRoles(Subject subject) => [.. (subject.Roles ?? []).OfType<string>()];

    /// <summary>
    /// Whether <paramref name="grant"/> reads no more history and lasts no longer than a token the caller could make
    /// (<see cref="CreateSubjectAsync"/>). The token itself, or a scope added to another one, would reach past them.
    /// </summary>
    private static bool IsWithin(OAuthGrantRecord grant, SubjectTokenCeiling? tokens) =>
        tokens is not null
        && (grant.LimitTo24Hours || !tokens.HistoryClamped)
        && !MembershipLiveness.Outlasts(tokens.AccessEndsAt, grant.ExpiresAt);

    /// <summary>
    /// The scopes a Nightscout <c>roles</c> list confers. Each entry is looked up as a role name
    /// first, covering both the seeded roles and any the instance defines itself, and is otherwise
    /// taken as a bare permission string, the shape <see cref="ScopeTranslator.ToPermissions"/> emits.
    /// A list of permission strings written back keeps its authority; a list of role names gets what
    /// those roles confer now, so a role that is gone confers nothing.
    /// </summary>
    private async Task<IReadOnlySet<string>> ResolveScopesAsync(List<string> roleNames)
    {
        if (roleNames.Count == 0)
        {
            return new HashSet<string>();
        }

        var definitions = (await _roleService.GetAllRolesAsync())
            .ToDictionary(r => r.Name, r => r.Permissions ?? [], StringComparer.Ordinal);

        var permissions = roleNames.SelectMany(name =>
            definitions.TryGetValue(name, out var defined) ? defined : [name]);

        return ScopeTranslator.FromPermissions(permissions);
    }

    /// <summary>
    /// <paramref name="grants"/> as subjects, each with the token <paramref name="tokens"/> lets its reader
    /// see. A grant with no stored digest (a <c>noc_</c> token, an import whose digest could not be
    /// rebuilt) has none to show.
    /// </summary>
    private async Task<List<Subject>> MapGrantsToLegacySubjectsAsync(
        IReadOnlyList<OAuthGrantRecord> grants, SubjectTokenCeiling? tokens)
    {
        List<Guid> shown = [.. grants.Where(g => IsWithin(g, tokens)).Select(g => g.Id)];
        var digests = await _grants.GetLegacyTokenDigestsAsync(shown, CancellationToken.None);
        return [.. grants.Select(g => MapGrantToLegacySubject(g, digests.GetValueOrDefault(g.Id)))];
    }

    /// <summary>
    /// Presents a direct grant in the shape the Nightscout subjects API returns. A grant with no stored
    /// role names has its scopes rendered as legacy permission strings instead. What either list confers
    /// when it is written back is on <see cref="ResolveScopesAsync"/>.
    /// </summary>
    private static Subject MapGrantToLegacySubject(OAuthGrantRecord grant, string? digest) =>
        new()
        {
            Id = grant.Id.ToString(),
            Name = grant.Label ?? "Unnamed",
            Notes = grant.Notes,
            Roles = grant.RoleNames is { } names
                ? [.. names]
                : [.. ScopeTranslator.ToPermissions(Scope.ForDisplay(grant.Scopes, grant.GrantType))],
            Created = grant.CreatedAt,
            Modified = grant.CreatedAt,
            AccessToken = digest is null ? null : LegacyNightscoutToken.Of(grant.Label ?? "Unnamed", digest),
        };

    // Role management methods
    /// <summary>
    /// Get all roles
    /// </summary>
    /// <returns>List of all roles</returns>
    public async Task<List<Role>> GetAllRolesAsync()
    {
        try
        {
            _logger.LogDebug("Getting all roles");

            var roles = await _roleService.GetAllRolesAsync();
            return roles.Select(MapToLegacyRole).ToList();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting all roles");
            throw;
        }
    }

    /// <summary>
    /// Get a role by ID
    /// </summary>
    /// <param name="id">Role ID</param>
    /// <returns>Role or null if not found</returns>
    public async Task<Role?> GetRoleByIdAsync(string id)
    {
        try
        {
            _logger.LogDebug("Getting role by ID: {Id}", id);

            if (!Guid.TryParse(id, out var guid))
            {
                _logger.LogDebug("Invalid role ID format: {Id}", id);
                return null;
            }

            var role = await _roleService.GetRoleByIdAsync(guid);
            return role != null ? MapToLegacyRole(role) : null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting role by ID: {Id}", id);
            throw;
        }
    }

    /// <summary>
    /// Create a new role
    /// </summary>
    /// <param name="role">Role to create</param>
    /// <returns>Created role</returns>
    public async Task<Role> CreateRoleAsync(Role role)
    {
        try
        {
            _logger.LogDebug("Creating new role: {Name}", role.Name);

            // Map to new Role model
            var newRole = new AuthRole
            {
                Name = role.Name,
                Permissions = role.Permissions?.ToList() ?? new List<string>(),
                Description = role.Notes,
                IsSystemRole = false,
            };

            var created = await _roleService.CreateRoleAsync(newRole);

            _logger.LogDebug(
                "Successfully created role: {Name} with ID: {Id}",
                created.Name,
                created.Id
            );

            return MapToLegacyRole(created);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error creating role: {Name}", role.Name);
            throw;
        }
    }

    /// <summary>
    /// Update an existing role
    /// </summary>
    /// <param name="role">Role to update</param>
    /// <returns>Updated role or null if not found</returns>
    public async Task<Role?> UpdateRoleAsync(Role role)
    {
        try
        {
            _logger.LogDebug("Updating role: {Id}", role.Id);

            if (string.IsNullOrEmpty(role.Id) || !Guid.TryParse(role.Id, out var guid))
            {
                _logger.LogDebug("Invalid role ID format: {Id}", role.Id);
                return null;
            }

            // Get existing role
            var existing = await _roleService.GetRoleByIdAsync(guid);
            if (existing == null)
            {
                return null;
            }

            // Update fields
            existing.Name = role.Name ?? existing.Name;
            existing.Permissions = role.Permissions?.ToList() ?? existing.Permissions;
            existing.Description = role.Notes ?? existing.Description;

            var updated = await _roleService.UpdateRoleAsync(existing);
            return updated != null ? MapToLegacyRole(updated) : null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error updating role: {Id}", role.Id);
            throw;
        }
    }

    /// <summary>
    /// Delete a role by ID
    /// </summary>
    /// <param name="id">Role ID</param>
    /// <returns>True if deleted, false if not found</returns>
    public async Task<bool> DeleteRoleAsync(string id)
    {
        try
        {
            _logger.LogDebug("Deleting role: {Id}", id);

            if (!Guid.TryParse(id, out var guid))
            {
                _logger.LogDebug("Invalid role ID format: {Id}", id);
                return false;
            }

            return await _roleService.DeleteRoleAsync(guid);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error deleting role: {Id}", id);
            throw;
        }
    }

    /// <summary>
    /// Initialize common Nightscout permissions
    /// </summary>
    private void InitializeCommonPermissions()
    {
        var commonPermissions = new[]
        {
            "*",
            "api:*",
            "api:*:read",
            "api:*:create",
            "api:*:update",
            "api:*:delete",
            "api:*:admin",
            "api:entries:*",
            "api:entries:read",
            "api:entries:create",
            "api:entries:update",
            "api:entries:delete",
            "api:treatments:*",
            "api:treatments:read",
            "api:treatments:create",
            "api:treatments:update",
            "api:treatments:delete",
            "api:devicestatus:*",
            "api:devicestatus:read",
            "api:devicestatus:create",
            "api:devicestatus:update",
            "api:devicestatus:delete",
            "api:profile:*",
            "api:profile:read",
            "api:profile:create",
            "api:profile:update",
            "api:profile:delete",
            "api:food:*",
            "api:food:read",
            "api:food:create",
            "api:food:update",
            "api:food:delete",
            "api:activity:*",
            "api:activity:read",
            "api:activity:create",
            "api:activity:update",
            "api:activity:delete",
            "readable",
            "denied",
            "admin",
        };

        _permissionTrie.Add(commonPermissions);

        var now = _time.GetUtcNow().UtcDateTime;
        lock (_permissionsLock)
        {
            foreach (var permission in commonPermissions)
            {
                _seenPermissions[permission] = new Permission
                {
                    Name = permission,
                    Count = 0,
                    FirstSeen = now,
                    LastSeen = now,
                };
            }
        }
    }

    /// <summary>
    /// Build a trie node for API response (recursive helper)
    /// </summary>
    /// <param name="trie">The permission trie</param>
    /// <returns>Root trie node</returns>
    private PermissionTrieNode BuildTrieNode(PermissionTrie trie)
    {
        // NOTE: The ShiroTrie library doesn't expose internal structure directly,
        // so we'll create a simplified representation based on the permissions
        var root = new PermissionTrieNode { Name = "root" };

        // We'll need to reconstruct the tree structure from the permissions
        // This is a simplified version - in a real implementation, we'd need
        // access to the internal trie structure or build our own
        var allPermissions = new List<string>();

        lock (_permissionsLock)
        {
            allPermissions.AddRange(_seenPermissions.Keys);
        }

        foreach (var permission in allPermissions)
        {
            var parts = permission.Split(':');
            var currentNode = root;

            for (int i = 0; i < parts.Length; i++)
            {
                var part = parts[i];

                if (!currentNode.Children.ContainsKey(part))
                {
                    currentNode.Children[part] = new PermissionTrieNode
                    {
                        Name = part,
                        IsLeaf = i == parts.Length - 1,
                    };
                }

                currentNode = currentNode.Children[part];

                // Update leaf status - a node is a leaf if it's at the end of this path
                // or if it represents a complete permission
                if (i == parts.Length - 1)
                {
                    currentNode.IsLeaf = true;
                }
            }
        }

        return root;
    }

    /// <summary>
    /// Map new Role model to legacy Role model for API compatibility
    /// </summary>
    private static Role MapToLegacyRole(AuthRole role)
    {
        return new Role
        {
            Id = role.Id.ToString(),
            Name = role.Name,
            Permissions = role.Permissions?.ToList() ?? new List<string>(),
            Notes = role.Description ?? "",
            Created = role.CreatedAt,
            Modified = role.UpdatedAt ?? role.CreatedAt,
        };
    }

    /// <summary>
    /// Dispose resources
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
            return;

        try
        {
            lock (_permissionsLock)
            {
                _seenPermissions.Clear();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error disposing AuthorizationService");
        }

        _disposed = true;
    }
}
