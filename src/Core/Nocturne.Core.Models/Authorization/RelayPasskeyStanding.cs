namespace Nocturne.Core.Models.Authorization;

/// <summary>
/// What Nocturne Relay's passkey rule asks of a subject: an owner of a site always keeps a way in that
/// does not go through the relay, which stops when the relay is down or the plan ends. So an owner
/// links a relay identity only while holding a passkey, keeps the last passkey or the last other
/// identity while relay identities would be left as the only way in, and nobody whose only way in is
/// the relay becomes an owner.
/// </summary>
/// <param name="IsOwner">Whether the subject owns any tenant.</param>
/// <param name="Passkeys">How many passkeys the subject holds.</param>
/// <param name="RelayIdentities">
/// How many Nocturne Relay identities of the relay's current client id the subject holds, whether or not
/// relay sign-in is on now: turning it back on keeps the client id, so they work again.
/// </param>
/// <param name="OtherIdentities">How many working identities of other providers the subject holds.</param>
public sealed record RelayPasskeyStanding(bool IsOwner, int Passkeys, int RelayIdentities, int OtherIdentities)
{
    public static readonly RelayPasskeyStanding None = new(false, 0, 0, 0);

    /// <summary>Whether the subject's only working identities are Nocturne Relay's, and there is at least one.</summary>
    public bool RelayIsOnlyIdentity => RelayIdentities > 0 && OtherIdentities == 0;

    /// <summary>Whether the subject signs in only through Nocturne Relay, so may not become an owner.</summary>
    public bool SignsInOnlyThroughRelay => Passkeys == 0 && RelayIsOnlyIdentity;

    /// <summary>Whether a relay identity may not be linked until the subject adds a passkey.</summary>
    public bool LinkNeedsPasskey => IsOwner && Passkeys == 0;

    /// <summary>Whether the subject's last passkey may not be removed.</summary>
    public bool KeepsLastPasskey => IsOwner && Passkeys == 1 && RelayIsOnlyIdentity;

    /// <summary>
    /// Whether one of the subject's working identities, of Nocturne Relay when <paramref name="isRelay"/>,
    /// may not be removed: without it, the owner would sign in only through the relay.
    /// </summary>
    public bool KeepsWorkingIdentity(bool isRelay) =>
        IsOwner && Passkeys == 0
        && (isRelay ? OtherIdentities == 0 && RelayIdentities > 1 : OtherIdentities == 1 && RelayIdentities > 0);
}
