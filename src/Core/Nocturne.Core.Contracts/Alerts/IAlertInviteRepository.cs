using Nocturne.Core.Models.Alerts;

namespace Nocturne.Core.Contracts.Alerts;

/// <summary>
/// The writes a caller makes to alert invites: an invite lasts <see cref="Lifetime"/>, and no longer than its
/// maker's access, and is redeemed once. Each method runs as the scope's reader on its tenant.
/// </summary>
public interface IAlertInviteRepository
{
    /// <summary>How long a new invite can be redeemed.</summary>
    static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);

    /// <summary>
    /// Stores a new invite with a fresh token, expiring after <see cref="Lifetime"/> or when its maker's
    /// access to the tenant ends, whichever is sooner. Stores nothing and returns
    /// null when its maker is not a member in force on the tenant at <see cref="NewAlertInvite.Now"/>,
    /// since no redeem could claim the invite.
    /// </summary>
    Task<AlertInviteRecord?> CreateAsync(NewAlertInvite invite, CancellationToken ct);

    /// <summary>
    /// The invite with <paramref name="token"/>, judged at <paramref name="now"/> by the rule
    /// <see cref="RedeemAsync"/> claims by, so it is refused exactly as a redeem at that moment would be.
    /// </summary>
    Task<AlertInviteValidity> ValidateAsync(string token, DateTime now, CancellationToken ct);

    /// <summary>
    /// Marks the invite with <paramref name="token"/> redeemed by <paramref name="subjectId"/>, judging it
    /// at <paramref name="now"/>. Of two redeems of one invite, one claims it and the other answers
    /// <see cref="AlertInviteRedemption.AlreadyRedeemed"/>. An invite whose maker is no longer a member in
    /// force answers <see cref="AlertInviteRedemption.Expired"/>, and one deleted while the redeem ran
    /// <see cref="AlertInviteRedemption.NotFound"/>.
    /// </summary>
    Task<AlertInviteRedemption> RedeemAsync(string token, Guid? subjectId, DateTime now, CancellationToken ct);

    /// <summary>
    /// Deletes the invite <paramref name="id"/> unless it is redeemed, including by a redeem that commits
    /// while the revoke runs, which answers <see cref="AlertInviteRevocation.AlreadyRedeemed"/>.
    /// </summary>
    Task<AlertInviteRevocation> RevokeAsync(Guid id, CancellationToken ct);
}
