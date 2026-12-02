using Microsoft.EntityFrameworkCore;
using Nocturne.API.Models.Peers;
using Nocturne.Core.Models.Peers;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Peers;

/// <summary>
/// The operator's word on other servers, and the one place it is judged: the policy, the listed and
/// blocked addresses, and the blocked keys. <see cref="PeerDirectory"/> and
/// <see cref="PeerIdentityClient"/> ask it before they read, write or send anything.
/// </summary>
/// <remarks>
/// A server is blocked when its address is blocked, or when any key it is judged with is: the keys
/// pinned for it and in use, the keys its identity document lists, and every key that announced one
/// of those. <see cref="PeerDirectory"/> passes all of them, on the context that holds the peer's
/// row locked, so no path pins, refreshes or reinstates past a block that another path would refuse.
/// </remarks>
public class PeerAdmission(INocturneDbContextFactory contexts, PeerIdentity identity)
{
    /// <summary>
    /// Why this server will not deal with the server at <paramref name="address"/>, or null when the
    /// policy admits it. Says nothing about its keys, or whether it is a peer yet.
    /// </summary>
    public async Task<PeerRefusal?> JudgeAsync(string address, CancellationToken ct)
    {
        if (NotAPeerAddress(address, out var normalized) is { } refusal)
            return refusal;

        await using var db = await contexts.CreatePlatformAsync(ct);
        return await JudgeAsync(db, normalized!, [], ct);
    }

    /// <summary>
    /// Why this server will not deal with the server at <paramref name="address"/> that shows or is
    /// pinned to <paramref name="keyIds"/>, or null when the policy admits it. Read on
    /// <paramref name="db"/>, so inside the caller's transaction.
    /// </summary>
    public async Task<PeerRefusal?> JudgeAsync(
        NocturneDbContext db, string address, IReadOnlyCollection<string> keyIds, CancellationToken ct)
    {
        if (NotAPeerAddress(address, out var normalized) is { } refusal)
            return refusal;

        var policy = await db.PlatformPolicy.AsNoTracking()
            .Select(p => (PeerPolicy?)p.PeerPolicy)
            .SingleOrDefaultAsync(ct) ?? PeerPolicy.Open;
        if (policy == PeerPolicy.Off)
            return PeerRefusal.PolicyOff;

        if (await IsBlockedAsync(db, normalized!, keyIds, ct))
            return PeerRefusal.Blocked;

        return policy == PeerPolicy.ListedOnly
            && !await db.PeerAddressRules.AnyAsync(
                r => r.Address == normalized && r.Disposition == PeerAddressDisposition.Listed, ct)
            ? PeerRefusal.NotListed
            : null;
    }

    /// <summary>
    /// The block rule alone, whatever the policy is set to: whether the operator blocked the
    /// address <paramref name="address"/> or any of <paramref name="keyIds"/>.
    /// </summary>
    public async Task<bool> IsBlockedAsync(
        NocturneDbContext db, string address, IReadOnlyCollection<string> keyIds, CancellationToken ct) =>
        await db.PeerAddressRules.AnyAsync(
            r => r.Address == address && r.Disposition == PeerAddressDisposition.Blocked, ct)
        || (keyIds.Count > 0 && await db.PeerKeyBlocks.AnyAsync(b => keyIds.Contains(b.KeyId), ct));

    private PeerRefusal? NotAPeerAddress(string address, out string? normalized)
    {
        if (!PeerAddress.TryNormalize(address, out normalized))
            return PeerRefusal.InvalidAddress;
        if (identity.Address is null)
            return PeerRefusal.Unavailable;
        return normalized == identity.Address ? PeerRefusal.Self : null;
    }
}
