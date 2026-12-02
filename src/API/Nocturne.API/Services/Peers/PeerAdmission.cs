using Nocturne.API.Models.Peers;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Models.Peers;

namespace Nocturne.API.Services.Peers;

/// <summary>
/// The operator's policy on other servers, judged for one address. <see cref="PeerDirectory"/> and
/// <see cref="PeerIdentityClient"/> ask it before they read, write or send anything.
/// </summary>
public class PeerAdmission(IPlatformPolicyRepository policies, PeerAddressRules rules, PeerIdentity identity)
{
    /// <summary>
    /// Why this server will not deal with the server at <paramref name="address"/>, or null when the
    /// policy admits it. Says nothing about whether the server is a peer yet.
    /// </summary>
    public async Task<PeerRefusal?> JudgeAsync(string address, CancellationToken ct)
    {
        if (!PeerAddress.TryNormalize(address, out var normalized))
            return PeerRefusal.InvalidAddress;
        if (identity.Address is null)
            return PeerRefusal.Unavailable;
        if (normalized == identity.Address)
            return PeerRefusal.Self;

        var policy = (await policies.GetAsync(ct)).PeerPolicy;
        if (policy == PeerPolicy.Off)
            return PeerRefusal.PolicyOff;

        var rule = await rules.FindAsync(normalized, ct);
        if (rule == PeerAddressDisposition.Blocked)
            return PeerRefusal.Blocked;

        return policy == PeerPolicy.ListedOnly && rule != PeerAddressDisposition.Listed
            ? PeerRefusal.NotListed
            : null;
    }
}
