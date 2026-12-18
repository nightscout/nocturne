using Nocturne.Core.Models.Authorization;

namespace Nocturne.Core.Contracts.Auth;

/// <summary>
/// A provider identity offered to the account whose confirmed address the provider asserted, until
/// that account's owner, signed in the usual way, adds or declines it.
/// </summary>
/// <param name="SubjectId">The account the identity is offered to.</param>
/// <param name="ProviderId">The provider that proved the identity.</param>
/// <param name="OidcSubjectId">The identity's subject claim at the provider.</param>
/// <param name="Issuer">The issuer the identity is keyed by.</param>
/// <param name="Email">The verified address the provider asserted.</param>
/// <param name="AccountName">What the provider account is called; null when the provider gives no name.</param>
/// <param name="BoundTenantId">The tenant the offer was made on; null on a host that resolves none.</param>
/// <param name="CreatedAt">When the offer was made (UTC).</param>
/// <param name="ExpiresAt">When it ends (UTC).</param>
public sealed record PendingIdentityLink(
    Guid SubjectId,
    Guid ProviderId,
    string OidcSubjectId,
    string Issuer,
    string Email,
    OidcAccountName? AccountName,
    Guid? BoundTenantId,
    DateTime CreatedAt,
    DateTime ExpiresAt);

/// <summary>
/// Stores <see cref="PendingIdentityLink"/>s. They are not tenant-scoped. An account's links also go
/// when its address changes (<see cref="ISubjectRepository"/>).
/// </summary>
public interface IPendingIdentityLinkRepository
{
    /// <summary>Stores <paramref name="link"/> and returns its id.</summary>
    Task<Guid> CreateAsync(PendingIdentityLink link, CancellationToken ct);

    /// <summary>
    /// The link <paramref name="id"/> names, when it has not expired at <paramref name="now"/>;
    /// otherwise null. Reading it leaves it.
    /// </summary>
    Task<PendingIdentityLink?> FindAsync(Guid id, DateTime now, CancellationToken ct);

    /// <summary>
    /// Deletes the link <paramref name="id"/> names and answers whether this call is the one that
    /// did: of two concurrent calls for one id, only one answers true.
    /// </summary>
    Task<bool> DeleteAsync(Guid id, CancellationToken ct);

    /// <summary>Deletes every link offered to <paramref name="subjectId"/> and returns how many it deleted.</summary>
    Task<int> DeleteForSubjectAsync(Guid subjectId, CancellationToken ct);

    /// <summary>
    /// Deletes at most <paramref name="batchSize"/> links that expired before
    /// <paramref name="cutoff"/> and returns how many it deleted.
    /// </summary>
    Task<int> DeleteExpiredAsync(DateTime cutoff, int batchSize, CancellationToken ct);
}
