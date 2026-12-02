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
/// looked up, pinned, refreshed or reinstated. Each of those asks <see cref="PeerAdmission"/> with
/// every key in play before it answers or writes, so nothing that holds a <see cref="Peer"/> got it
/// past the operator's policy.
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
/// <item><see cref="ReconcileAsync"/>, the refresh: a new key is pinned only if a key pinned and in
/// use announced it (<see cref="PeerKeyAnnouncements"/>), and a pinned key the document no longer
/// lists is retired, for good.</item>
/// <item><see cref="ReinstateAsync"/>, when the operator has looked at what a suspended peer's
/// document shows now and accepts those keys. Only this ends a suspension. A site owner's
/// approval does not: the row is the whole server's, and after a peer's address is taken over one
/// owner could otherwise make every site trust the new key. Accepting a peer's changed key for one
/// site's link alone is the link's to model (#4845) and is not built here.</item>
/// </list>
/// <para>
/// Two things suspend a peer, and only on a refresh: its document names another address, or lists a
/// key this server has never pinned and no key in use announced. A key this server pinned once and
/// has since retired suspends nothing. A document that lists one is an old document, from a cache
/// or from a refresh that was overtaken, and nothing in it is applied. Nor is a document that was
/// asked for before the peer's row last changed (<see cref="Held.Revision"/>): the row already
/// holds a newer answer. A request that fails verification suspends nothing either: anyone can
/// send one in a peer's name, and it would let them cut any link.
/// </para>
/// </remarks>
public class PeerDirectory(
    INocturneDbContextFactory contexts, PeerAdmission admission, PeerIdentityClient client, TimeProvider time)
{
    /// <summary>The peer at <paramref name="address"/>, if this server may deal with it now.</summary>
    public async Task<PeerLookup> FindAsync(string address, CancellationToken ct)
    {
        if (!PeerAddress.TryNormalize(address, out var normalized))
            return PeerLookup.Refused(PeerRefusal.InvalidAddress);

        await using var db = await contexts.CreatePlatformAsync(ct);
        return await LookupAsync(db, normalized, (await LoadAsync(db, normalized, forUpdate: false, ct))?.Peer, ct);
    }

    /// <summary>
    /// Makes the server at <paramref name="address"/> a peer, pinned to the keys of the identity
    /// document it serves now. Call it when a site owner approves a link. A peer already pinned is
    /// refreshed as <see cref="ReconcileAsync"/> does, and a suspended one is refused.
    /// </summary>
    public async Task<PeerLookup> PinAsync(string address, CancellationToken ct)
    {
        if (!PeerAddress.TryNormalize(address, out var normalized))
            return PeerLookup.Refused(PeerRefusal.InvalidAddress);

        string? seen;
        await using (var before = await contexts.CreatePlatformAsync(ct))
            seen = (await LoadAsync(before, normalized, forUpdate: false, ct))?.Revision;

        var fetch = await client.FetchAsync(normalized, ct);
        if (Unusable(fetch) is { } refusal)
            return PeerLookup.Refused(refusal);

        var now = time.GetUtcNow().UtcDateTime;
        var document = fetch.Document;
        var meets = document is not null && PeerProtocol.Negotiate(document.ProtocolVersions) is not null;

        await using var db = await contexts.CreatePlatformAsync(ct);
        return await db.ExecuteInTransactionAsync(async token =>
        {
            var refused = await admission.JudgeAsync(
                db, normalized, document?.Keys.Select(k => k.Kid).ToList() ?? [], token);

            // The insert waits out another transaction that is making the same peer, so exactly one
            // approval pins it and every other one finds the row.
            var id = Guid.CreateVersion7();
            var made = meets && refused is null && await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                INSERT INTO peers (id, address, first_linked_at, protocol_versions, sys_created_at, sys_updated_at)
                VALUES ({id}, {normalized}, {now}, {document!.ProtocolVersions.ToArray()}, {now}, {now})
                ON CONFLICT (address) DO NOTHING
                """,
                token) == 1;
            if (made)
                await PinKeysAsync(db, id, document!.Keys, underKeyId: _ => null, now, token);

            return await LoadAsync(db, normalized, forUpdate: !made, token) switch
            {
                null => PeerLookup.Refused(
                    refused ?? (document is null ? PeerRefusal.InvalidDocument : PeerRefusal.IncompatibleProtocol)),
                var held when made => await LookupAsync(db, normalized, held.Peer, token),
                var held => await RefreshLockedAsync(db, held, seen, fetch, now, token),
            };
        }, ct: ct);
    }

    /// <summary>
    /// Reads the identity document of the peer at <paramref name="address"/> again and brings its
    /// pins up to it, or suspends the peer. The rule is on <see cref="PeerDirectory"/>. A peer that
    /// does not answer, or answers with something that is not a document, is left as it was.
    /// </summary>
    public async Task<PeerLookup> ReconcileAsync(string address, CancellationToken ct)
    {
        if (!PeerAddress.TryNormalize(address, out var normalized))
            return PeerLookup.Refused(PeerRefusal.InvalidAddress);

        string? seen;
        await using (var before = await contexts.CreatePlatformAsync(ct))
        {
            var held = await LoadAsync(before, normalized, forUpdate: false, ct);
            var known = await LookupAsync(before, normalized, held?.Peer, ct);
            if (known.Refusal is { } unknown and not PeerRefusal.IncompatibleProtocol)
                return PeerLookup.Refused(unknown);
            seen = held!.Revision;
        }

        var fetch = await client.FetchAsync(normalized, ct);
        if (Unusable(fetch) is { } refusal)
            return PeerLookup.Refused(refusal);

        var now = time.GetUtcNow().UtcDateTime;

        await using var db = await contexts.CreatePlatformAsync(ct);
        return await db.ExecuteInTransactionAsync(async token =>
            await LoadAsync(db, normalized, forUpdate: true, token) is { } held
                ? await RefreshLockedAsync(db, held, seen, fetch, now, token)
                : PeerLookup.Refused(PeerRefusal.Unknown), ct: ct);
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

        var pins = new Pins(row);
        return fetch.Document is { } document
            ? (new PeerIdentityReview(
                row.Id,
                row.Address,
                row.Address,
                document.Keys.Select(k => k.Kid).ToList(),
                pins.InUseIds,
                Unannounced(row.Address, pins.InUse, pins.RetiredIds, document, out _)), null)
            : (new PeerIdentityReview(row.Id, row.Address, fetch.StatedAddress!, [], pins.InUseIds, []), null);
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

        var shown = document.Keys.Select(k => k.Kid).ToList();
        if (!shown.ToHashSet().SetEquals(acceptedKeyIds))
            return PeerLookup.Refused(PeerRefusal.DocumentChanged);
        if (PeerProtocol.Negotiate(document.ProtocolVersions) is null)
            return PeerLookup.Refused(PeerRefusal.IncompatibleProtocol);

        var now = time.GetUtcNow().UtcDateTime;
        var versions = document.ProtocolVersions.ToArray();

        await using var db = await contexts.CreatePlatformAsync(ct);
        return await db.ExecuteInTransactionAsync(
            async token =>
            {
                if (await LoadAsync(db, address, forUpdate: true, token) is not { } held)
                    return PeerLookup.Refused(PeerRefusal.Unknown);

                var pins = new Pins(held.Peer);
                if (await admission.JudgeAsync(db, address, [.. pins.InUseIds, .. shown], token) is { } refused)
                    return PeerLookup.Refused(refused);
                if (held.Peer.SuspendedAt is null)
                    return PeerLookup.Refused(PeerRefusal.NotSuspended);

                await db.Peers
                    .Where(p => p.Id == id)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(p => p.SuspendedAt, (DateTime?)null)
                        .SetProperty(p => p.SuspensionReason, (PeerSuspensionReason?)null)
                        .SetProperty(p => p.ProtocolVersions, versions)
                        .SetProperty(p => p.SysUpdatedAt, now), token);
                await RetireKeysNotInAsync(db, id, shown, now, token);
                await PinKeysAsync(db, id, document.Keys, underKeyId: _ => null, now, token);

                return await LookupAsync(db, address, (await LoadAsync(db, address, forUpdate: false, token))?.Peer, token);
            },
            // A retry after a commit that landed would find the peer reinstated and answer that
            // there was nothing to lift, and the audit row would say the operator failed.
            verifySucceeded: async (result, token) => result.Peer is null || await db.Peers.AnyAsync(
                p => p.Id == id && p.SuspendedAt == null && p.SysUpdatedAt == now, token),
            ct: ct);
    }

    /// <summary>Every server this one has linked with, for the operator.</summary>
    public async Task<IReadOnlyList<PeerSummary>> ListAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        var rows = await db.Peers.AsNoTracking()
            .Include(p => p.Keys)
            .OrderBy(p => p.Address)
            .ToListAsync(ct);

        var peers = new List<PeerSummary>();
        foreach (var row in rows)
        {
            var keyIds = row.Keys.Where(k => k.RetiredAt == null).OrderBy(k => k.PinnedAt).Select(k => k.KeyId).ToList();
            peers.Add(new PeerSummary(
                row.Id,
                row.Address,
                await admission.IsBlockedAsync(db, row.Address, keyIds, ct) ? PeerStatus.Blocked
                    : row.SuspendedAt is not null ? PeerStatus.Suspended
                    : PeerStatus.Active,
                row.FirstLinkedAt,
                row.SuspendedAt,
                row.SuspensionReason,
                keyIds));
        }

        return peers;
    }

    /// <summary>
    /// The ids of the keys <paramref name="document"/> lists that this server has never pinned
    /// (they are in neither <paramref name="inUse"/> nor <paramref name="retiredIds"/>) and that no
    /// key in use reaches through <paramref name="admitted"/>. Any such key is a change nothing
    /// announced.
    /// </summary>
    internal static IReadOnlyList<string> Unannounced(
        string address,
        IReadOnlyList<PeerJwk> inUse,
        IReadOnlyCollection<string> retiredIds,
        PeerIdentityDocument document,
        out IReadOnlyDictionary<string, PeerKeyAnnouncements.Admitted> admitted)
    {
        var followed = PeerKeyAnnouncements.Follow(address, inUse, document.KeyAnnouncements);
        admitted = followed;
        var known = inUse.Select(k => k.Kid).Concat(retiredIds).ToHashSet();
        return document.Keys
            .Select(k => k.Kid)
            .Where(id => !known.Contains(id) && !followed.ContainsKey(id))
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
    /// The refresh, with the peer's row locked. <paramref name="seen"/> is the row's revision from
    /// before the document was asked for.
    /// </summary>
    private async Task<PeerLookup> RefreshLockedAsync(
        NocturneDbContext db, Held held, string? seen, PeerIdentityFetch fetch, DateTime now, CancellationToken ct)
    {
        var row = held.Peer;
        var pins = new Pins(row);
        var document = fetch.Document;
        IReadOnlyDictionary<string, PeerKeyAnnouncements.Admitted> admitted =
            new Dictionary<string, PeerKeyAnnouncements.Admitted>();
        var unannounced = document is null
            ? []
            : Unannounced(row.Address, pins.InUse, pins.RetiredIds, document, out admitted);

        // Every key in play, so a blocked key neither stays pinned nor announces another.
        string[] inPlay = [.. pins.InUseIds, .. document?.Keys.Select(k => k.Kid) ?? [], .. admitted.Keys];
        if (await admission.JudgeAsync(db, row.Address, inPlay, ct) is { } refused)
            return PeerLookup.Refused(refused);
        if (row.SuspendedAt is not null)
            return PeerLookup.Refused(PeerRefusal.Suspended);
        if (held.Revision != seen)
            return await LookupAsync(db, row.Address, row, ct);

        if (document is null)
            return await SuspendAsync(db, row.Id, PeerSuspensionReason.AddressChanged, now, ct);
        if (unannounced.Count > 0)
            return await SuspendAsync(db, row.Id, PeerSuspensionReason.KeyChanged, now, ct);
        if (document.Keys.Any(k => pins.RetiredIds.Contains(k.Kid)))
            return await LookupAsync(db, row.Address, row, ct);

        await RetireKeysNotInAsync(db, row.Id, document.Keys.Select(k => k.Kid).ToList(), now, ct);
        await PinKeysAsync(
            db, row.Id, document.Keys.Where(k => admitted.ContainsKey(k.Kid)), k => admitted[k.Kid].UnderKeyId, now, ct);

        var versions = document.ProtocolVersions.ToArray();
        await db.Peers
            .Where(p => p.Id == row.Id)
            .ExecuteUpdateAsync(s => s
                .SetProperty(p => p.ProtocolVersions, versions)
                .SetProperty(p => p.SysUpdatedAt, now), ct);

        return await LookupAsync(db, row.Address, (await LoadAsync(db, row.Address, forUpdate: false, ct))?.Peer, ct);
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

    /// <summary>
    /// What the server is to this one now, <paramref name="row"/> being its row or null when it has
    /// none: refused by the operator's policy, not a peer, suspended, or a peer.
    /// </summary>
    private async Task<PeerLookup> LookupAsync(NocturneDbContext db, string address, PeerEntity? row, CancellationToken ct)
    {
        var pins = row is null ? null : new Pins(row);
        if (await admission.JudgeAsync(db, address, pins?.InUseIds ?? [], ct) is { } refused)
            return PeerLookup.Refused(refused);
        if (row is null)
            return PeerLookup.Refused(PeerRefusal.Unknown);
        if (row.SuspendedAt is not null)
            return PeerLookup.Refused(PeerRefusal.Suspended);
        if (PeerProtocol.Negotiate(row.ProtocolVersions) is not { } version)
            return PeerLookup.Refused(PeerRefusal.IncompatibleProtocol);

        return new PeerLookup(new Peer(row.Id, row.Address, version, pins!.InUse), null);
    }

    /// <summary>
    /// The peer's row with its keys, and the revision of the row. With <paramref name="forUpdate"/>
    /// the row is locked until the transaction ends, so two refreshes, or a refresh and a
    /// reinstatement, decide one after the other.
    /// </summary>
    private static async Task<Held?> LoadAsync(NocturneDbContext db, string address, bool forUpdate, CancellationToken ct)
    {
        var rows = forUpdate
            ? db.Database.SqlQuery<PeerRowRevision>(
                $"""SELECT id AS "Id", xmin::text AS "Revision" FROM peers WHERE address = {address} FOR UPDATE""")
            : db.Database.SqlQuery<PeerRowRevision>(
                $"""SELECT id AS "Id", xmin::text AS "Revision" FROM peers WHERE address = {address}""");
        if ((await rows.ToListAsync(ct)).SingleOrDefault() is not { } found)
            return null;

        var peer = await db.Peers.AsNoTracking().Include(p => p.Keys).SingleAsync(p => p.Id == found.Id, ct);
        return new Held(peer, found.Revision);
    }

    private static PeerJwk Parse(string json) =>
        JsonSerializer.Deserialize<PeerJwk>(json)
        ?? throw new InvalidOperationException("A pinned peer key has no public key.");

    /// <param name="Peer">The row and its keys.</param>
    /// <param name="Revision">
    /// PostgreSQL's <c>xmin</c> of the row: the transaction that last wrote it, so it changes with
    /// every pin, refresh, suspension and reinstatement, each of which updates the row. A document
    /// asked for under one revision is not applied to a row that has another.
    /// </param>
    private sealed record Held(PeerEntity Peer, string Revision);

    /// <summary>The keys pinned for a peer: those in use, and the ids of those since retired.</summary>
    private sealed class Pins(PeerEntity row)
    {
        public IReadOnlyList<PeerJwk> InUse { get; } =
            row.Keys.Where(k => k.RetiredAt == null).OrderBy(k => k.PinnedAt).Select(k => Parse(k.PublicJwk)).ToList();

        public IReadOnlyList<string> InUseIds => InUse.Select(k => k.Kid).ToList();

        public IReadOnlySet<string> RetiredIds { get; } =
            row.Keys.Where(k => k.RetiredAt != null).Select(k => k.KeyId).ToHashSet();
    }
}

/// <summary>What <c>PeerDirectory</c> reads of a peer's row to lock it and to tell whether it changed.</summary>
internal sealed class PeerRowRevision
{
    public Guid Id { get; set; }

    public string Revision { get; set; } = string.Empty;
}
