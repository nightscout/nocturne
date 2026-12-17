namespace Nocturne.Core.Contracts.Auth;

/// <summary>
/// A provider identity offered to the account whose confirmed address the provider asserted, until
/// that account's owner signs in the usual way.
/// </summary>
/// <param name="SubjectId">The account the identity is offered to.</param>
/// <param name="ProviderId">The provider that proved the identity.</param>
/// <param name="OidcSubjectId">The identity's subject claim at the provider.</param>
/// <param name="Issuer">The issuer the identity is keyed by.</param>
/// <param name="Email">The verified address the provider asserted.</param>
/// <param name="BoundTenantId">The tenant the offer was made on; null on a host that resolves none.</param>
/// <param name="CreatedAt">When the offer was made (UTC).</param>
/// <param name="ExpiresAt">When it stops being redeemable (UTC).</param>
public sealed record PendingIdentityLink(
    Guid SubjectId,
    Guid ProviderId,
    string OidcSubjectId,
    string Issuer,
    string Email,
    Guid? BoundTenantId,
    DateTime CreatedAt,
    DateTime ExpiresAt);

/// <summary>Stores <see cref="PendingIdentityLink"/>s. They are not tenant-scoped.</summary>
public interface IPendingIdentityLinkRepository
{
    /// <summary>Stores <paramref name="link"/> and returns its id.</summary>
    Task<Guid> CreateAsync(PendingIdentityLink link, CancellationToken ct);

    /// <summary>
    /// Deletes the link <paramref name="id"/> names and returns it, when it has not expired at
    /// <paramref name="now"/>; null when there is none or it has expired. Of two concurrent calls
    /// for one id, only one gets the link.
    /// </summary>
    Task<PendingIdentityLink?> ConsumeAsync(Guid id, DateTime now, CancellationToken ct);

    /// <summary>
    /// Deletes at most <paramref name="batchSize"/> links that expired before
    /// <paramref name="cutoff"/> and returns how many it deleted.
    /// </summary>
    Task<int> DeleteExpiredAsync(DateTime cutoff, int batchSize, CancellationToken ct);
}
