using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.Core.Contracts.Auth;

/// <summary>
/// Manages guest access links: creation, activation, validation, and revocation.
/// </summary>
public interface IGuestLinkService
{
    /// <summary>
    /// Makes a guest link to <paramref name="dataOwnerSubjectId"/>'s data. The creator's access and the number of
    /// active links are read under the creator's membership lock, in the transaction that stores the link. That lock
    /// orders the count because a creator makes links to their own data only.
    /// </summary>
    /// <param name="dataOwnerSubjectId">
    /// Whose data the link reads, and whose active links are counted.
    /// </param>
    /// <param name="creator">
    /// Who makes the link, with the latest it may expire: the end of what they may give, so a link cannot
    /// outlast the membership of the person who made it. The link is stored with the earliest of its normal
    /// lifetime, this end and the creator's access end read again under their lock
    /// (<see cref="IOAuthGrantRepository.CreateMadeAsync"/>), so no end leaves the link its normal lifetime only
    /// while the creator's access has no end.
    /// </param>
    /// <param name="label">The name the link is stored with.</param>
    /// <param name="baseUrl">The origin the link's URL is built on.</param>
    /// <param name="creatorScopes">What the creator may give, as <paramref name="caller"/> judges it again.</param>
    /// <param name="caller">
    /// The creator to read again under their lock; null for one held to no membership, whose access is the request's.
    /// </param>
    /// <param name="scopes">
    /// What the link may read, which must be within <paramref name="creatorScopes"/>. Null or empty gives
    /// the default guest scopes the creator holds.
    /// </param>
    /// <param name="limitTo24Hours">Whether the link reads only the last 24 hours.</param>
    /// <param name="ct">Stops the write.</param>
    /// <exception cref="CallerAccessLoweredException">The creator holds less than the request read.</exception>
    /// <exception cref="InputRefusedException">The data owner has the most active links they can have.</exception>
    /// <exception cref="MemberAccessChangedException">The creator was removed before the link was stored.</exception>
    Task<GuestLinkCreationResult> CreateGuestLinkAsync(
        Guid dataOwnerSubjectId,
        CredentialMaker creator,
        string label,
        string baseUrl,
        IReadOnlySet<string> creatorScopes,
        CallerStanding? caller,
        IEnumerable<string>? scopes = null,
        bool limitTo24Hours = false,
        CancellationToken ct = default);

    Task<GuestLinkActivationResult> ActivateAsync(
        string code,
        string? ipAddress,
        string? userAgent,
        CancellationToken ct = default);

    /// <summary>
    /// What the redeemed link <paramref name="grantId"/> reads, or null when it reads nothing now: it is revoked or
    /// expired, the access of the member who made it is paused, or that member may no longer give any of it.
    /// </summary>
    Task<GuestSessionInfo?> ValidateSessionAsync(Guid grantId, CancellationToken ct = default);

    /// <summary>
    /// <see cref="ValidateSessionAsync"/>, telling a link that is gone from one that works again when the access of the
    /// member who made it is resumed. A pause or a resume that commits meanwhile does not make such a link look
    /// gone.
    /// </summary>
    Task<GuestSessionReading> ReadSessionAsync(Guid grantId, CancellationToken ct = default);

    Task<IReadOnlyList<GuestLinkInfo>> GetGuestLinksAsync(
        Guid dataOwnerSubjectId,
        bool includeDismissed = false,
        CancellationToken ct = default);

    Task<bool> RevokeAsync(Guid grantId, Guid requestingSubjectId, CancellationToken ct = default);

    Task<bool> DismissAsync(Guid grantId, Guid requestingSubjectId, CancellationToken ct = default);

    /// <summary>
    /// Whether the current tenant has a guest code that can be redeemed now: not yet used,
    /// revoked or expired, and not made by a member whose access is paused.
    /// </summary>
    Task<bool> HasRedeemableCodeAsync(CancellationToken ct = default);
}

/// <summary>What a redeemed guest link reads now, and, when that is nothing, whether only a pause stops it.</summary>
public sealed record GuestSessionReading(GuestSessionInfo? Session, bool Paused);

public record GuestLinkCreationResult(string Code, string FullUrl, GuestLinkInfo Info);

/// <summary>
/// The categories a member may put on a new guest link: the guest vocabulary narrowed to the scopes
/// they hold, and the subset a link gets when none are chosen.
/// </summary>
public record GuestLinkScopeOptions(IReadOnlyList<string> Available, IReadOnlyList<string> Defaults);

public record GuestLinkActivationResult(bool Success, GuestSessionInfo? Session, string? Error);

/// <summary>
/// A validated guest session. <paramref name="TenantId"/> is the tenant the underlying grant
/// belongs to; callers must compare it against the tenant resolved for the request before
/// honouring the session.
/// </summary>
public record GuestSessionInfo(
    Guid GrantId,
    Guid TenantId,
    Guid DataOwnerSubjectId,
    IReadOnlyList<string> Scopes,
    string? Label,
    DateTime ExpiresAt,
    bool LimitTo24Hours = false);

public record GuestLinkInfo
{
    public required Guid Id { get; init; }
    public required Guid DataOwnerSubjectId { get; init; }
    public required Guid CreatedBySubjectId { get; init; }
    public required string Label { get; init; }
    public required List<string> Scopes { get; init; }
    public required DateTime CreatedAt { get; init; }
    public required DateTime ExpiresAt { get; init; }
    public DateTime? ActivatedAt { get; init; }
    public string? ActivatedIp { get; init; }
    public DateTime? RevokedAt { get; init; }
    public DateTime? DismissedAt { get; init; }
    public required GuestLinkStatus Status { get; init; }
}

public enum GuestLinkStatus
{
    Pending,
    Active,
    Expired,
    Revoked
}
