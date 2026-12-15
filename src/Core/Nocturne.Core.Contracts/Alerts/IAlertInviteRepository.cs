using Nocturne.Core.Models.Alerts;

namespace Nocturne.Core.Contracts.Alerts;

/// <summary>
/// The writes a caller makes to alert invites: an invite lasts <see cref="Lifetime"/>.
/// A redeem or revoke reads the invite, then saves, with no concurrency check: two concurrent redeems can both
/// succeed, and a revoke can delete an invite a redeem has just used. Each method runs as the scope's reader on its tenant.
/// </summary>
public interface IAlertInviteRepository
{
    /// <summary>How long a new invite can be redeemed.</summary>
    static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);

    /// <summary>Stores a new invite with a fresh token.</summary>
    Task<AlertInviteRecord> CreateAsync(NewAlertInvite invite, CancellationToken ct);

    /// <summary>The invite with <paramref name="token"/>, or null when there is none.</summary>
    Task<AlertInviteRecord?> FindByTokenAsync(string token, CancellationToken ct);

    /// <summary>
    /// Marks the invite with <paramref name="token"/> redeemed by <paramref name="subjectId"/>, judging it
    /// at <paramref name="now"/>. An invite deleted between the read and the write answers
    /// <see cref="AlertInviteRedemption.NotFound"/>, as a missing one does.
    /// </summary>
    Task<AlertInviteRedemption> RedeemAsync(string token, Guid? subjectId, DateTime now, CancellationToken ct);

    /// <summary>
    /// Deletes the unredeemed invite <paramref name="id"/>. An invite deleted between the read and the
    /// write answers <see cref="AlertInviteRevocation.NotFound"/>, as a missing one does.
    /// </summary>
    Task<AlertInviteRevocation> RevokeAsync(Guid id, CancellationToken ct);
}
