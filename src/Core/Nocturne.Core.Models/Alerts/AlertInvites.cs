namespace Nocturne.Core.Models.Alerts;

/// <summary>An alert invite as the repository stores it.</summary>
public sealed record AlertInviteRecord(
    Guid Id,
    string Token,
    Guid AlertRuleChannelId,
    string PermissionScope,
    bool IsUsed,
    DateTime ExpiresAt,
    DateTime CreatedAt);

/// <summary>An alert invite to store, made by <paramref name="CreatedBy"/> at <paramref name="Now"/>.</summary>
public sealed record NewAlertInvite(Guid CreatedBy, Guid AlertRuleChannelId, string PermissionScope, DateTime Now);

/// <summary>
/// An alert invite as a redeem at the same moment would judge it: <paramref name="Refusal"/> is what that
/// redeem would answer, or null when it would claim the invite.
/// </summary>
/// <param name="Invite">The stored invite, or null when there is none.</param>
/// <param name="Refusal">
/// <see cref="AlertInviteRedemption.NotFound"/>, <see cref="AlertInviteRedemption.AlreadyRedeemed"/> or
/// <see cref="AlertInviteRedemption.Expired"/>; null when the invite can be redeemed.
/// </param>
public sealed record AlertInviteValidity(AlertInviteRecord? Invite, AlertInviteRedemption? Refusal);

/// <summary>What redeeming an alert invite did.</summary>
public enum AlertInviteRedemption
{
    /// <summary>The invite is now used by the caller.</summary>
    Redeemed,

    /// <summary>No such invite, or it was deleted while the redeem ran.</summary>
    NotFound,

    /// <summary>The invite has been redeemed already.</summary>
    AlreadyRedeemed,

    /// <summary>The invite has expired, or its maker is no longer a member in force.</summary>
    Expired,

    /// <summary>The invite is redeemable, but the caller names no subject to record it for.</summary>
    NoSubject,
}

/// <summary>What revoking an alert invite did.</summary>
public enum AlertInviteRevocation
{
    /// <summary>The invite is deleted.</summary>
    Revoked,

    /// <summary>No such invite.</summary>
    NotFound,

    /// <summary>The invite has been redeemed, so it stays.</summary>
    AlreadyRedeemed,
}
