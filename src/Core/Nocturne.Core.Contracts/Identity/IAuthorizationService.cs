using Nocturne.Core.Models;
using CredentialMaker = Nocturne.Core.Models.Authorization.CredentialMaker;

namespace Nocturne.Core.Contracts.Identity;

/// <summary>
/// The tokens of the subjects API a caller may be shown: those that last no longer and reach no further
/// back than one the caller could create.
/// </summary>
/// <param name="AccessEndsAt">When a token the caller creates would end; null when it would not.</param>
/// <param name="HistoryClamped">Whether a token the caller creates would read only the last 24 hours.</param>
public sealed record SubjectTokenCeiling(DateTime? AccessEndsAt, bool HistoryClamped);

/// <summary>
/// Service for handling authorization operations including JWT generation and permission management.
/// </summary>
/// <seealso cref="Subject"/>
/// <seealso cref="Role"/>
/// <seealso cref="Auth.ISubjectService"/>
/// <seealso cref="Auth.IRoleService"/>
public interface IAuthorizationService
{
    /// <param name="accessToken">Access token to exchange</param>
    Task<AuthorizationResponse?> GenerateJwtFromAccessTokenAsync(string accessToken);

    /// <summary>
    /// Get all permissions that have been seen by the system
    /// </summary>
    /// <returns>List of permissions with usage statistics</returns>
    Task<PermissionsResponse> GetAllPermissionsAsync();

    /// <summary>
    /// Get permission hierarchy structure as a trie
    /// </summary>
    /// <returns>Permission trie structure</returns>
    Task<PermissionTrieResponse> GetPermissionTrieAsync();

    /// <summary>
    /// Check if a permission is allowed for a subject
    /// </summary>
    /// <returns>True if permission is granted</returns>
    Task<bool> CheckPermissionAsync(string subjectId, string permission);

    // Subject management methods
    /// <param name="tokens">Which tokens the reader may be shown; null for none.</param>
    Task<List<Subject>> GetAllSubjectsAsync(SubjectTokenCeiling? tokens);

    /// <returns>Subject or null if not found</returns>
    Task<Subject?> GetSubjectByIdAsync(string id);

    /// <summary>
    /// Mints a Nightscout API token as a device credential. It expires when
    /// <paramref name="maker"/>'s access ends, and never when that does not end or there is no maker.
    /// </summary>
    /// <param name="subject">The name, roles and notes of the subject.</param>
    /// <param name="maker">The member who creates it; null for a system write.</param>
    /// <param name="hashedSecret">
    /// The SHA-1 of the API secret the caller signed in with, in lower-case hex, so the token is the one
    /// a client works out from that secret and the subject's id; null for any other credential.
    /// </param>
    /// <exception cref="Auth.MemberAccessChangedException">The maker was removed before the token was stored.</exception>
    Task<Subject> CreateSubjectAsync(Subject subject, CredentialMaker? maker, string? hashedSecret);

    /// <param name="subject">The subject's id and the fields to change.</param>
    /// <param name="tokens">Which tokens the caller may be shown; null for none.</param>
    /// <returns>Updated subject or null if not found</returns>
    Task<Subject?> UpdateSubjectAsync(Subject subject, SubjectTokenCeiling? tokens);

    /// <returns>True if deleted, false if not found</returns>
    Task<bool> DeleteSubjectAsync(string id);

    // Role management methods
    Task<List<Role>> GetAllRolesAsync();

    /// <returns>Role or null if not found</returns>
    Task<Role?> GetRoleByIdAsync(string id);

    Task<Role> CreateRoleAsync(Role role);

    /// <returns>Updated role or null if not found</returns>
    Task<Role?> UpdateRoleAsync(Role role);

    /// <returns>True if deleted, false if not found</returns>
    Task<bool> DeleteRoleAsync(string id);
}
