using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Models.Peers;
using Nocturne.Core.Models.Peers;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Peers;

/// <summary>
/// The servers this one has linked with (<c>peers</c>, <c>peer_keys</c>), and the only place one is
/// looked up, pinned, refreshed or reinstated. Each of those asks <see cref="PeerAdmission"/>
/// first, and refuses a server that shows or is pinned to a key in <see cref="PeerKeyBlocks"/>, so
/// nothing that holds a <see cref="Peer"/> got it past the operator's policy.
/// </summary>
/// <remarks>
/// A peer is its address and the keys pinned for it, one row for every site on this server. What
/// is known about a peer comes only from the identity document this server itself reads from the
/// peer's address (<see cref="PeerIdentityClient"/>). No caller hands one in: a document a caller
/// could supply would let whoever reaches that caller pin a key, or suspend a healthy peer, for
/// every site.
/// <list type="bullet">
/// <item><see cref="PinAsync"/>, when a site owner approves a link: a server this one has not met
/// becomes a peer with the keys its document lists. For a peer already pinned an approval is a
/// refresh and nothing more.</item>
/// <item><see cref="ReconcileAsync"/>, the refresh: a new key is pinned only if a key already
/// pinned announced it (<see cref="PeerKeyAnnouncements"/>), and a pinned key the document no
/// longer lists is retired. A document that names another address, or lists a key nothing pinned
/// announced, suspends the peer.</item>
/// <item><see cref="ReinstateAsync"/>, when the operator has looked at what a suspended peer's
/// document shows now and accepts those keys. Only this ends a suspension. A site owner's
/// approval does not: the row is the whole server's, and after a peer's address is taken over one
/// owner could otherwise make every site trust the new key. Accepting a peer's changed key for one
/// site's link alone is the link's to model (#4845) and is not built here.</item>
/// </list>
/// Nothing else suspends a peer. A request that fails verification suspends nothing: anyone can
/// send one in a peer's name, and it would let them cut any link.
/// </remarks>
public class PeerDirectory(
    INocturneDbContextFactory contexts, PeerAdmission admission, PeerIdentityClient client, TimeProvider time)
{
    /// <summary>The peer at <paramref name="address"/>, if this server may deal with it now.</summary>
    public async Task<PeerLookup> FindAsync(string address, CancellationToken ct)
    {
        if (await admission.JudgeAsync(address, ct) is { } refusal)
            return PeerLookup.Refused(refusal);

        PeerAddress.TryNormalize(address, out var normalized);
        await using var db = await contexts.CreatePlatformAsync(ct);
        return await ReadAsync(db, normalized!, ct);
    }

    /// <summary>
    /// Makes the server at <paramref name="address"/> a peer, pinned to the keys of the identity
    /// document it serves now. Call it when a site owner approves a link. A peer already pinned is
    /// refreshed as <see cref="ReconcileAsync"/> does, and a suspended one is refused.
    /// </summary>
    public async Task<PeerLookup> PinAsync(string address, CancellationToken ct)
    {
        var fetch = await client.FetchAsync(address, ct);
        if (Unusable(fetch) is { } refusal)
            return PeerLookup.Refused(refusal);

        PeerAddress.TryNormalize(address, out var normalized);
        var now = time.GetUtcNow().UtcDateTime;
        var document = fetch.Document;
        var meets = document is not null && PeerProtocol.Negotiate(document.ProtocolVersions) is not null;

        await using var db = await contexts.CreatePlatformAsync(ct);
        return await db.ExecuteInTransactionAsync(async token =>
        {
            var blocked = document is not null
                && await PeerKeyBlocks.AnyAsync(db, document.Keys.Select(k => k.Kid).ToList(), token);

            // The insert waits out another transaction that is making the same peer, so exactly one
            // approval pins it and every other one finds the row and refreshes.
            var id = Guid.CreateVersion7();
            var made = meets && !blocked && await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                INSERT INTO peers (id, address, first_linked_at, protocol_versions, sys_created_at, sys_updated_at)
                VALUES ({id}, {normalized}, {now}, {document!.ProtocolVersions.ToArray()}, {now}, {now})
                ON CONFLICT (address) DO NOTHING
                """,
                token) == 1;
            if (made)
            {
                await PinKeysAsync(db, id, document!.Keys, underKeyId: _ => null, now, token);
                return await ReadAsync(db, normalized!, token);
            }

            if (await LockAsync(db, normalized!, token) is not { } row)
            {
                return PeerLookup.Refused(
                    document is null ? PeerRefusal.InvalidDocument
                    : blocked ? PeerRefusal.Blocked
                    : PeerRefusal.IncompatibleProtocol);
            }

            return row.SuspendedAt is not null
                ? PeerLookup.Refused(PeerRefusal.Suspended)
                : await ReconcileLockedAsync(db, row, fetch, now, token);
        }, ct: ct);
    }

    /// <summary>
    /// Reads the identity document of the peer at <paramref name="address"/> again and brings its
    /// pins up to it, or suspends the peer when the document shows a change nothing announced. The
    /// rule is on <see cref="PeerDirectory"/>. A peer that does not answer, or answers with
    /// something that is not a document, is left as it was.
    /// </summary>
    public async Task<PeerLookup> ReconcileAsync(string address, CancellationToken ct)
    {
        var known = await FindAsync(address, ct);
        if (known.Refusal is { } unknown and not PeerRefusal.IncompatibleProtocol)
            return PeerLookup.Refused(unknown);

        var fetch = await client.FetchAsync(address, ct);
        if (Unusable(fetch) is { } refusal)
            return PeerLookup.Refused(refusal);

        PeerAddress.TryNormalize(address, out var normalized);
        var now = time.GetUtcNow().UtcDateTime;

        await using var db = await contexts.CreatePlatformAsync(ct);
        return await db.ExecuteInTransactionAsync(async token =>
            await LockAsync(db, normalized!, token) switch
            {
                null => PeerLookup.Refused(PeerRefusal.Unknown),
                { SuspendedAt: not null } => PeerLookup.Refused(PeerRefusal.Suspended),
                var row => await ReconcileLockedAsync(db, row, fetch, now, token),
            }, ct: ct);
    }

    /// <summary>
    /// What the identity document of peer <paramref name="id"/> shows now, beside what is pinned
    /// for it, or why that cannot be read.
    /// </summary>
    public async Task<(PeerIdentityReview? Review, PeerRefusal? Refusal)> ReviewAsync(Guid id, CancellationToken ct)
    {
        PeerEntity? row;
        await using (var db = await contexts.CreatePlatformAsync(ct))
            row = await db.Peers.AsNoTracking().Include(p => p.Keys).SingleOrDefaultAsync(p => p.Id == id, ct);
        if (row is null)
            return (null, PeerRefusal.Unknown);

        var fetch = await client.FetchAsync(row.Address, ct);
        if (Unusable(fetch) is { } refusal)
            return (null, refusal);

        var pinned = row.Keys.Where(k => k.RetiredAt == null).Select(k => Parse(k.PublicJwk)).ToList();
        var pinnedIds = pinned.Select(k => k.Kid).ToList();
        return fetch.Document is { } document
            ? (new PeerIdentityReview(
                row.Id,
                row.Address,
                row.Address,
                document.Keys.Select(k => k.Kid).ToList(),
                pinnedIds,
                Unannounced(row.Address, pinned, document, out _)), null)
            : (new PeerIdentityReview(row.Id, row.Address, fetch.StatedAddress!, [], pinnedIds, []), null);
    }

    /// <summary>
    /// Ends the suspension of peer <paramref name="id"/> and pins the keys its identity document
    /// lists now, which must be exactly <paramref name="acceptedKeyIds"/>: the operator accepts the
    /// keys they were shown by <see cref="ReviewAsync"/>, not whatever the peer serves a moment later.
    /// </summary>
    public async Task<PeerLookup> ReinstateAsync(Guid id, IReadOnlyCollection<string> acceptedKeyIds, CancellationToken ct)
    {
        string? address;
        await using (var lookup = await contexts.CreatePlatformAsync(ct))
            address = await lookup.Peers.Where(p => p.Id == id).Select(p => p.Address).SingleOrDefaultAsync(ct);
        if (address is null)
            return PeerLookup.Refused(PeerRefusal.Unknown);

        var fetch = await client.FetchAsync(address, ct);
        if (Unusable(fetch) is { } refusal)
            return PeerLookup.Refused(refusal);
        if (fetch.Document is not { } document)
            return PeerLookup.Refused(PeerRefusal.InvalidDocument);
        if (!document.Keys.Select(k => k.Kid).ToHashSet().SetEquals(acceptedKeyIds))
            return PeerLookup.Refused(PeerRefusal.DocumentChanged);
        if (PeerProtocol.Negotiate(document.ProtocolVersions) is null)
            return PeerLookup.Refused(PeerRefusal.IncompatibleProtocol);

        var now = time.GetUtcNow().UtcDateTime;
        var versions = document.ProtocolVersions.ToArray();

        await using var db = await contexts.CreatePlatformAsync(ct);
        return await db.ExecuteInTransactionAsync(async token =>
        {
            if (await LockAsync(db, address, token) is not { } row)
                return PeerLookup.Refused(PeerRefusal.Unknown);
            if (row.SuspendedAt is null)
                return PeerLookup.Refused(PeerRefusal.NotSuspended);
            if (await PeerKeyBlocks.AnyAsync(db, document.Keys.Select(k => k.Kid).ToList(), token))
                return PeerLookup.Refused(PeerRefusal.Blocked);

            await db.Peers
                .Where(p => p.Id == row.Id)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.SuspendedAt, (DateTime?)null)
                    .SetProperty(p => p.SuspensionReason, (PeerSuspensionReason?)null)
                    .SetProperty(p => p.ProtocolVersions, versions)
                    .SetProperty(p => p.SysUpdatedAt, now), token);
            await RetireKeysNotInAsync(db, row.Id, document.Keys.Select(k => k.Kid).ToList(), now, token);
            await PinKeysAsync(db, row.Id, document.Keys, underKeyId: _ => null, now, token);

            return await ReadAsync(db, address, token);
        }, ct: ct);
    }

    /// <summary>Every server this one has linked with, for the operator.</summary>
    public async Task<IReadOnlyList<PeerSummary>> ListAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        var blocked = await db.PeerAddressRules.AsNoTracking()
            .Where(r => r.Disposition == PeerAddressDisposition.Blocked)
            .Select(r => r.Address)
            .ToListAsync(ct);
        var blockedKeys = await db.PeerKeyBlocks.AsNoTracking().Select(b => b.KeyId).ToListAsync(ct);
        var rows = await db.Peers.AsNoTracking()
            .Include(p => p.Keys)
            .OrderBy(p => p.Address)
            .ToListAsync(ct);

        return rows
            .Select(p => (Row: p, KeyIds: p.Keys.Where(k => k.RetiredAt == null).OrderBy(k => k.PinnedAt).Select(k => k.KeyId).ToList()))
            .Select(p => new PeerSummary(
                p.Row.Id,
                p.Row.Address,
                blocked.Contains(p.Row.Address) || p.KeyIds.Intersect(blockedKeys).Any() ? PeerStatus.Blocked
                    : p.Row.SuspendedAt is not null ? PeerStatus.Suspended
                    : PeerStatus.Active,
                p.Row.FirstLinkedAt,
                p.Row.SuspendedAt,
                p.Row.SuspensionReason,
                p.KeyIds))
            .ToList();
    }

    /// <summary>
    /// The ids of the keys <paramref name="document"/> lists that are neither in
    /// <paramref name="pinned"/> nor reached from a pinned key through <paramref name="admitted"/>.
    /// Any such key is a change nothing announced.
    /// </summary>
    internal static IReadOnlyList<string> Unannounced(
        string address,
        IReadOnlyList<PeerJwk> pinned,
        PeerIdentityDocument document,
        out IReadOnlyDictionary<string, PeerKeyAnnouncements.Admitted> admitted)
    {
        var followed = PeerKeyAnnouncements.Follow(address, pinned, document.KeyAnnouncements);
        admitted = followed;
        var pinnedIds = pinned.Select(k => k.Kid).ToHashSet();
        return document.Keys
            .Select(k => k.Kid)
            .Where(id => !pinnedIds.Contains(id) && !followed.ContainsKey(id))
            .ToList();
    }

    /// <summary>The refusal a fetch that produced nothing to judge amounts to, or null.</summary>
    private static PeerRefusal? Unusable(PeerIdentityFetch fetch) => fetch.Failure switch
    {
        PeerIdentityFetchFailure.Refused => fetch.Refusal,
        PeerIdentityFetchFailure.Unreachable => PeerRefusal.Unreachable,
        PeerIdentityFetchFailure.NoDocument => PeerRefusal.NoDocument,
        PeerIdentityFetchFailure.Invalid => PeerRefusal.InvalidDocument,
        _ => null,
    };

    /// <summary>
    /// The peer's row, locked until the transaction ends, so two refreshes, or a refresh and a
    /// reinstatement, decide one after the other.
    /// </summary>
    private static async Task<PeerEntity?> LockAsync(NocturneDbContext db, string address, CancellationToken ct)
    {
        var ids = await db.Database
            .SqlQuery<Guid>($"""SELECT id AS "Value" FROM peers WHERE address = {address} FOR UPDATE""")
            .ToListAsync(ct);
        return ids.Count == 0 ? null : await db.Peers.AsNoTracking().SingleAsync(p => p.Id == ids[0], ct);
    }

    private static async Task<PeerLookup> ReconcileLockedAsync(
        NocturneDbContext db, PeerEntity row, PeerIdentityFetch fetch, DateTime now, CancellationToken ct)
    {
        if (fetch.Document is not { } document)
            return await SuspendAsync(db, row.Id, PeerSuspensionReason.AddressChanged, now, ct);

        var pinned = (await db.PeerKeys.AsNoTracking()
                .Where(k => k.PeerId == row.Id && k.RetiredAt == null)
                .Select(k => k.PublicJwk)
                .ToListAsync(ct))
            .Select(Parse)
            .ToList();
        if (Unannounced(row.Address, pinned, document, out var admitted).Count > 0)
            return await SuspendAsync(db, row.Id, PeerSuspensionReason.KeyChanged, now, ct);

        await RetireKeysNotInAsync(db, row.Id, document.Keys.Select(k => k.Kid).ToList(), now, ct);
        await PinKeysAsync(
            db, row.Id, document.Keys.Where(k => admitted.ContainsKey(k.Kid)), k => admitted[k.Kid].UnderKeyId, now, ct);

        var versions = document.ProtocolVersions.ToArray();
        await db.Peers
            .Where(p => p.Id == row.Id)
            .ExecuteUpdateAsync(s => s
                .SetProperty(p => p.ProtocolVersions, versions)
                .SetProperty(p => p.SysUpdatedAt, now), ct);

        return await ReadAsync(db, row.Address, ct);
    }

    private static async Task<PeerLookup> SuspendAsync(
        NocturneDbContext db, Guid peerId, PeerSuspensionReason reason, DateTime now, CancellationToken ct)
    {
        await db.Peers
            .Where(p => p.Id == peerId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(p => p.SuspendedAt, (DateTime?)now)
                .SetProperty(p => p.SuspensionReason, (PeerSuspensionReason?)reason)
                .SetProperty(p => p.SysUpdatedAt, now), ct);
        return PeerLookup.Refused(PeerRefusal.Suspended);
    }

    /// <summary>Pins each key, or brings back one that was retired, under the key that announced it.</summary>
    private static async Task PinKeysAsync(
        NocturneDbContext db,
        Guid peerId,
        IEnumerable<PeerJwk> keys,
        Func<PeerJwk, string?> underKeyId,
        DateTime now,
        CancellationToken ct)
    {
        foreach (var key in keys)
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                INSERT INTO peer_keys (id, peer_id, key_id, algorithm, public_jwk, pinned_at, announced_under_key_id, sys_created_at)
                VALUES ({Guid.CreateVersion7()}, {peerId}, {key.Kid}, {key.Alg}, {JsonSerializer.Serialize(key)}, {now}, {underKeyId(key)}, {now})
                ON CONFLICT (peer_id, key_id) DO UPDATE
                SET retired_at = NULL, announced_under_key_id = EXCLUDED.announced_under_key_id, pinned_at = EXCLUDED.pinned_at
                """,
                ct);
        }
    }

    private static Task RetireKeysNotInAsync(
        NocturneDbContext db, Guid peerId, List<string> keyIds, DateTime now, CancellationToken ct) =>
        db.PeerKeys
            .Where(k => k.PeerId == peerId && k.RetiredAt == null && !keyIds.Contains(k.KeyId))
            .ExecuteUpdateAsync(s => s.SetProperty(k => k.RetiredAt, (DateTime?)now), ct);

    private static async Task<PeerLookup> ReadAsync(NocturneDbContext db, string address, CancellationToken ct)
    {
        var row = await db.Peers.AsNoTracking()
            .Include(p => p.Keys)
            .SingleOrDefaultAsync(p => p.Address == address, ct);
        if (row is null)
            return PeerLookup.Refused(PeerRefusal.Unknown);

        var keys = row.Keys.Where(k => k.RetiredAt == null).ToList();
        if (await PeerKeyBlocks.AnyAsync(db, keys.Select(k => k.KeyId).ToList(), ct))
            return PeerLookup.Refused(PeerRefusal.Blocked);
        if (row.SuspendedAt is not null)
            return PeerLookup.Refused(PeerRefusal.Suspended);
        if (PeerProtocol.Negotiate(row.ProtocolVersions) is not { } version)
            return PeerLookup.Refused(PeerRefusal.IncompatibleProtocol);

        return new PeerLookup(
            new Peer(row.Id, row.Address, version, keys.Select(k => Parse(k.PublicJwk)).ToList()), null);
    }

    private static PeerJwk Parse(string json) =>
        JsonSerializer.Deserialize<PeerJwk>(json)
        ?? throw new InvalidOperationException("A pinned peer key has no public key.");
}
