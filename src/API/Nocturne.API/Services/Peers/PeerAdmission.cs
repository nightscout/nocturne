using Microsoft.EntityFrameworkCore;
using Nocturne.API.Models.Peers;
using Nocturne.Core.Models.Peers;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Peers;

/// <summary>
/// The operator's word on other servers, and the one place it is judged: the policy, the listed and
/// blocked addresses, and the blocked keys. <see cref="PeerDirectory"/> and
/// <see cref="PeerIdentityClient"/> ask it before they read, write or send anything.
/// </summary>
/// <remarks>
/// A server is blocked when its address is blocked, or when any key it is judged with is. Which
/// keys those are is not this type's to choose: <see cref="PeerDirectory.KeysThatCount"/> is the
/// one place that says, and it includes every key held for the peer, in use or retired, and every
/// key that announced one, however long ago, so a key found to be compromised after the peer moved
/// on from it still blocks the peer.
/// <para>
/// Anything that writes what a peer is judged on, and anything that writes the operator's lists,
/// first takes <see cref="HoldAsync"/> in its transaction. A block therefore lands either before a
/// refresh judges or after it commits, never between the two.
/// </para>
/// </remarks>
public class PeerAdmission(INocturneDbContextFactory contexts, PeerIdentity identity)
{
    private const int LockClass = 0x4E50_4144;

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
    /// Why this server will not deal with the server at <paramref name="address"/> for which
    /// <paramref name="keyIds"/> count, or null when the policy admits it. Read on
    /// <paramref name="db"/>, so inside the caller's transaction.
    /// </summary>
    public Task<PeerRefusal?> JudgeAsync(
        NocturneDbContext db, string address, IReadOnlyCollection<string> keyIds, CancellationToken ct) =>
        JudgeAsync(db, address, keyIds, [], ct);

    /// <summary>
    /// As <see cref="JudgeAsync(NocturneDbContext, string, IReadOnlyCollection{string}, CancellationToken)"/>,
    /// for a peer and a document it serves: <see cref="PeerRefusal.Blocked"/> when the address or one
    /// of <paramref name="held"/>, the keys that count for the peer as it stands, is blocked, and
    /// <see cref="PeerRefusal.DocumentBlocked"/> when only one of <paramref name="shown"/>, the keys
    /// that count for the document, is.
    /// </summary>
    public async Task<PeerRefusal?> JudgeAsync(
        NocturneDbContext db,
        string address,
        IReadOnlyCollection<string> held,
        IReadOnlyCollection<string> shown,
        CancellationToken ct)
    {
        if (NotAPeerAddress(address, out var normalized) is { } refusal)
            return refusal;

        var policy = await db.PlatformPolicy.AsNoTracking()
            .Select(p => (PeerPolicy?)p.PeerPolicy)
            .SingleOrDefaultAsync(ct) ?? PeerPolicy.Open;
        if (policy == PeerPolicy.Off)
            return PeerRefusal.PolicyOff;

        var rulings = await RulingsAsync(db, [normalized!], [.. held, .. shown], ct);
        if (rulings.Block(normalized!, held))
            return PeerRefusal.Blocked;
        if (shown.Any(rulings.BlockedKeyIds.Contains))
            return PeerRefusal.DocumentBlocked;

        return policy == PeerPolicy.ListedOnly && !rulings.List(normalized!) ? PeerRefusal.NotListed : null;
    }

    /// <summary>
    /// What the operator said of <paramref name="addresses"/> and which of <paramref name="keyIds"/>
    /// are blocked, in one query however many there are.
    /// </summary>
    public async Task<PeerRulings> RulingsAsync(
        NocturneDbContext db,
        IReadOnlyCollection<string> addresses,
        IReadOnlyCollection<string> keyIds,
        CancellationToken ct)
    {
        var rows = await db.Database
            .SqlQuery<PeerRuling>(
                $"""
                SELECT address AS "Subject", disposition AS "Disposition" FROM peer_address_rules WHERE address = ANY({addresses.ToArray()})
                UNION ALL
                SELECT key_id, NULL FROM peer_key_blocks WHERE key_id = ANY({keyIds.ToArray()})
                """)
            .ToListAsync(ct);

        return new PeerRulings(
            rows.Where(r => r.Disposition is not null)
                .ToDictionary(r => r.Subject, r => Enum.Parse<PeerAddressDisposition>(r.Disposition!)),
            rows.Where(r => r.Disposition is null).Select(r => r.Subject).ToHashSet());
    }

    /// <summary>The blocked keys among <paramref name="keyIds"/>.</summary>
    public async Task<IReadOnlySet<string>> BlockedAmongAsync(
        NocturneDbContext db, IReadOnlyCollection<string> keyIds, CancellationToken ct) =>
        (await RulingsAsync(db, [], keyIds, ct)).BlockedKeyIds;

    /// <summary>
    /// Holds, until the transaction on <paramref name="db"/> ends, the one lock that orders every
    /// change to the operator's lists against every pin, refresh and reinstatement. Every one of
    /// those waits for it, so whoever holds it reads and writes the database and does nothing else.
    /// </summary>
    public Task HoldAsync(NocturneDbContext db, CancellationToken ct) =>
        db.LockForTransactionAsync(LockClass, "peer-admission", ct);

    private PeerRefusal? NotAPeerAddress(string address, out string? normalized)
    {
        if (!PeerAddress.TryNormalize(address, out normalized))
            return PeerRefusal.InvalidAddress;
        if (identity.Address is null)
            return PeerRefusal.Unavailable;
        return normalized == identity.Address ? PeerRefusal.Self : null;
    }
}

/// <summary>What the operator said of some addresses, and the blocked keys among some key ids.</summary>
public sealed record PeerRulings(
    IReadOnlyDictionary<string, PeerAddressDisposition> Addresses, IReadOnlySet<string> BlockedKeyIds)
{
    /// <summary>The block rule: the address is blocked, or one of the keys that count for it is.</summary>
    public bool Block(string address, IEnumerable<string> keyIds) =>
        (Addresses.TryGetValue(address, out var disposition) && disposition == PeerAddressDisposition.Blocked)
        || keyIds.Any(BlockedKeyIds.Contains);

    public bool List(string address) =>
        Addresses.TryGetValue(address, out var disposition) && disposition == PeerAddressDisposition.Listed;
}

/// <summary>A row of the operator's lists as <see cref="PeerAdmission.RulingsAsync"/> reads them together.</summary>
internal sealed class PeerRuling
{
    /// <summary>An address, or a key id when <see cref="Disposition"/> is null.</summary>
    public string Subject { get; set; } = string.Empty;

    public string? Disposition { get; set; }
}
