namespace Nocturne.Core.Models.Authorization;

/// <summary>
/// What Nocturne Relay's passkey rule asks of a subject: a tenant owner links a relay identity only
/// while holding a passkey, and keeps their last passkey while relay identities are their only other
/// way in. Sign-in through the relay stops when the relay is down or the plan ends; a passkey does not.
/// </summary>
/// <param name="IsOwner">Whether the subject owns any tenant.</param>
/// <param name="Passkeys">How many passkeys the subject holds.</param>
/// <param name="RelayIsOnlyOtherWayIn">
/// Whether the subject holds a working relay identity and no other working OIDC identity.
/// </param>
public sealed record RelayPasskeyStanding(bool IsOwner, int Passkeys, bool RelayIsOnlyOtherWayIn)
{
    public static readonly RelayPasskeyStanding None = new(false, 0, false);

    /// <summary>Whether a relay identity may not be linked until the subject adds a passkey.</summary>
    public bool LinkNeedsPasskey => IsOwner && Passkeys == 0;

    /// <summary>Whether the subject's last passkey may not be removed.</summary>
    public bool KeepsLastPasskey => IsOwner && RelayIsOnlyOtherWayIn;
}
