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
/// looked up, pinned, refreshed, reviewed or reinstated. Each of those judges the peer through
/// <see cref="PeerAdmission"/> on the keys <see cref="KeysThatCount"/> gives, so nothing that holds
/// a <see cref="Peer"/> got it past the operator's policy.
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
/// lists is retired. Every key on the way is kept, retired, with the key that announced it, so a
/// peer's keys can always be traced back to the ones an owner or the operator accepted.</item>
/// <item><see cref="ReinstateAsync"/>, when the operator has looked at what a suspended peer's
/// document shows now and accepts those keys. Only this ends a suspension, and only this brings a
/// retired key back into use. A site owner's approval does neither: the row is the whole server's,
/// and after a peer's address is taken over one owner could otherwise make every site trust the
/// new key. Accepting a peer's changed key for one site's link alone is the link's to model
/// (#4845) and is not built here.</item>
/// </list>
/// <para>
/// A refresh suspends a peer for one of three things in the document it read, each with its own
/// <see cref="PeerSuspensionReason"/>: it names another address; it lists a key this server never
/// pinned and no key in use announced; it lists a key this server pinned and has since retired.
/// Nothing else suspends. A document asked for before the peer's row last changed
/// (<see cref="Held.Revision"/>) is not applied at all: the row already holds a newer answer. A
/// request that fails verification suspends nothing: anyone can send one in a peer's name, and it
/// would let them cut any link.
/// </para>
/// <para>
/// Pin, refresh and reinstate judge and write in one transaction, with the peer's row locked and
/// under <see cref="PeerAdmission.HoldAsync"/>. A lookup takes no lock, since every request a peer
/// sends is one; it judges what is stored at that moment, which is why the keys that announced a
/// peer's keys are stored and not only checked on the way in.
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
        var row = await db.Peers.AsNoTracking().Include(p => p.Keys).SingleOrDefaultAsync(p => p.Address == normalized, ct);
        return await LookupAsync(db, normalized, row, ct);
    }

    /// <summary>
    /// The key with id <paramref name="keyId"/> pinned and in use for the server at
    /// <paramref name="address"/>, or null. One query, and no judgment: a caller checks a signature
    /// with it and then asks <see cref="FindAsync"/>, so that what costs more is spent only on a
    /// request that some pinned key did sign.
    /// </summary>
    public async Task<PeerJwk?> FindKeyInUseAsync(string address, string keyId, CancellationToken ct)
    {
        if (!PeerAddress.TryNormalize(address, out var normalized))
            return null;

        await using var db = await contexts.CreatePlatformAsync(ct);
        var jwk = await db.PeerKeys.AsNoTracking()
            .Where(k => k.Peer!.Address == normalized && k.KeyId == keyId && k.RetiredAt == null)
            .Select(k => k.PublicJwk)
            .SingleOrDefaultAsync(ct);
        return jwk is null ? null : Parse(jwk);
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
            await admission.HoldAsync(db, token);
            var refused = await admission.JudgeAsync(db, normalized, KeysThatCount(null, document, NoneAdmitted), token);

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
                await PinAcceptedAsync(db, id, document!, Claimed(document), now, token);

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
        {
            await admission.HoldAsync(db, token);
            return await LoadAsync(db, normalized, forUpdate: true, token) is { } held
                ? await RefreshLockedAsync(db, held, seen, fetch, now, token)
                : PeerLookup.Refused(PeerRefusal.Unknown);
        }, ct: ct);
    }

    /// <summary>
    /// What the identity document of peer <paramref name="id"/> shows now, beside what is pinned
    /// for it and what the operator blocked, or why that cannot be read.
    /// </summary>
    public async Task<(PeerIdentityReview? Review, PeerRefusal? Refusal)> ReviewAsync(Guid id, CancellationToken ct)
    {
        PeerEntity? row;
        await using (var before = await contexts.CreatePlatformAsync(ct))
            row = await before.Peers.AsNoTracking().Include(p => p.Keys).SingleOrDefaultAsync(p => p.Id == id, ct);
        if (row is null)
            return (null, PeerRefusal.Unknown);

        var fetch = await client.FetchAsync(row.Address, ct);
        if (Unusable(fetch) is { } refusal)
            return (null, refusal);

        var pins = new Pins(row);
        var document = fetch.Document;
        var presented = document is null
            ? NoneAdmitted
            : PeerKeyAnnouncements.Follow(row.Address, pins.Known, document.KeyAnnouncements);
        var served = document?.Keys.Select(k => k.Kid).ToList() ?? [];

        await using var db = await contexts.CreatePlatformAsync(ct);
        var rulings = await admission.RulingsAsync(db, [row.Address], KeysThatCount(row, document, presented), ct);
        return (new PeerIdentityReview(
            row.Id,
            row.Address,
            document is null ? fetch.StatedAddress! : row.Address,
            served,
            pins.InUseIds,
            document is null ? [] : Unannounced(row.Address, pins, document, out _),
            served.Where(pins.RetiredIds.Contains).ToList(),
            pins.InUseIds.Union(served)
                .Where(keyId => Lineage([keyId], row, presented, document).Overlaps(rulings.BlockedKeyIds))
                .ToList()), null);
    }

    /// <summary>
    /// Ends the suspension of peer <paramref name="id"/> and pins the keys its identity document
    /// lists now, which must be exactly <paramref name="acceptedKeyIds"/>: the operator accepts the
    /// keys they were shown by <see cref="ReviewAsync"/>, not whatever the peer serves a moment later.
    /// </summary>
    public async Task<PeerLookup> ReinstateAsync(Guid id, IReadOnlyCollection<string> acceptedKeyIds, CancellationToken ct)
    {
        string? address;
        string? seen;
        await using (var before = await contexts.CreatePlatformAsync(ct))
        {
            address = await before.Peers.Where(p => p.Id == id).Select(p => p.Address).SingleOrDefaultAsync(ct);
            if (address is null)
                return PeerLookup.Refused(PeerRefusal.Unknown);
            seen = (await LoadAsync(before, address, forUpdate: false, ct))?.Revision;
        }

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
        return await db.ExecuteInTransactionJudgedByCommitAsync(
            async token =>
            {
                await admission.HoldAsync(db, token);
                if (await LoadAsync(db, address, forUpdate: true, token) is not { } held)
                    return PeerLookup.Refused(PeerRefusal.Unknown);

                // The operator accepts the keys; the announcements still say where each came from,
                // and a key any known key of this peer announced keeps that as its lineage.
                var pins = new Pins(held.Peer);
                var presented = PeerKeyAnnouncements.Follow(address, pins.Known, document.KeyAnnouncements);
                if (await admission.JudgeAsync(db, address, KeysThatCount(held.Peer, document, presented), token) is { } refused)
                    return PeerLookup.Refused(refused);
                if (held.Peer.SuspendedAt is null)
                    return PeerLookup.Refused(PeerRefusal.NotSuspended);
                if (held.Revision != seen)
                    return PeerLookup.Refused(PeerRefusal.ChangedMeanwhile);

                await db.Peers
                    .Where(p => p.Id == id)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(p => p.SuspendedAt, (DateTime?)null)
                        .SetProperty(p => p.SuspensionReason, (PeerSuspensionReason?)null)
                        .SetProperty(p => p.ProtocolVersions, versions)
                        .SetProperty(p => p.SysUpdatedAt, now), token);
                await RetireKeysNotInAsync(db, id, shown, now, token);
                await db.PeerKeys
                    .Where(k => k.PeerId == id && k.RetiredAt != null && shown.Contains(k.KeyId))
                    .ExecuteUpdateAsync(s => s.SetProperty(k => k.RetiredAt, (DateTime?)null).SetProperty(k => k.PinnedAt, now), token);
                var lineage = Claimed(document).ToDictionary();
                foreach (var (keyId, admitted) in presented)
                    lineage[keyId] = admitted;
                await PinAcceptedAsync(db, id, document, lineage, now, token);

                return await LookupAsync(db, address, (await LoadAsync(db, address, forUpdate: false, token))?.Peer, token);
            },
            standsWithoutCheck: result => result.Peer is null,
            ct);
    }

    /// <summary>Every server this one has linked with, for the operator.</summary>
    public async Task<IReadOnlyList<PeerSummary>> ListAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        var rows = await db.Peers.AsNoTracking()
            .Include(p => p.Keys)
            .OrderBy(p => p.Address)
            .ToListAsync(ct);
        var counted = rows.ToDictionary(r => r.Id, r => KeysThatCount(r, null, NoneAdmitted));
        var rulings = await admission.RulingsAsync(
            db, rows.Select(r => r.Address).ToList(), counted.Values.SelectMany(keys => keys).ToHashSet(), ct);

        return rows
            .Select(row => new PeerSummary(
                row.Id,
                row.Address,
                rulings.Block(row.Address, counted[row.Id]) ? PeerStatus.Blocked
                    : row.SuspendedAt is not null ? PeerStatus.Suspended
                    : PeerStatus.Active,
                row.FirstLinkedAt,
                row.SuspendedAt,
                row.SuspensionReason,
                new Pins(row).InUseIds))
            .ToList();
    }

    /// <summary>
    /// The keys that count for a peer when the operator's blocks are judged, and the only place
    /// that says which they are: the keys pinned for it and in use, the keys
    /// <paramref name="document"/> lists, the keys <paramref name="admitted"/> reaches, and for
    /// each of those every key that announced it, back to a key nothing announced. What announced
    /// what is read from the lineage stored with the peer's keys, from <paramref name="admitted"/>,
    /// and from what the document's own announcements say
    /// (<see cref="PeerKeyAnnouncements.Claimed"/>).
    /// </summary>
    /// <param name="row">The peer's row with all its keys, or null for a server that is not a peer.</param>
    /// <param name="document">The document being judged, or null when the peer is only looked up.</param>
    /// <param name="admitted">The keys the document's announcements admit, or none.</param>
    internal static IReadOnlySet<string> KeysThatCount(
        PeerEntity? row,
        PeerIdentityDocument? document,
        IReadOnlyDictionary<string, PeerKeyAnnouncements.Admitted> admitted) =>
        Lineage(
            [
                .. row?.Keys.Where(k => k.RetiredAt == null).Select(k => k.KeyId) ?? [],
                .. document?.Keys.Select(k => k.Kid) ?? [],
                .. admitted.Keys,
            ],
            row,
            admitted,
            document);

    /// <summary>
    /// <paramref name="keyIds"/> and every key that announced one of them. The lineage stored with
    /// the peer's keys says so first, then <paramref name="admitted"/>, then what
    /// <paramref name="document"/> claims.
    /// </summary>
    private static HashSet<string> Lineage(
        IEnumerable<string> keyIds,
        PeerEntity? row,
        IReadOnlyDictionary<string, PeerKeyAnnouncements.Admitted> admitted,
        PeerIdentityDocument? document)
    {
        var announcedUnder = Claimed(document).ToDictionary(a => a.Key, a => a.Value.UnderKeyId);
        foreach (var (keyId, key) in admitted)
            announcedUnder[keyId] = key.UnderKeyId;
        foreach (var key in row?.Keys.Where(k => k.AnnouncedUnderKeyId is not null) ?? [])
            announcedUnder[key.KeyId] = key.AnnouncedUnderKeyId!;

        var lineage = new HashSet<string>(keyIds);
        var pending = new Queue<string>(lineage);
        while (pending.TryDequeue(out var keyId))
        {
            if (announcedUnder.TryGetValue(keyId, out var parent) && lineage.Add(parent))
                pending.Enqueue(parent);
        }

        return lineage;
    }

    /// <summary>
    /// The ids of the keys <paramref name="document"/> lists that this server has never pinned and
    /// that no key in use reaches through <paramref name="admitted"/>. Any such key is a change
    /// nothing announced.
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

    private static IReadOnlyList<string> Unannounced(
        string address,
        Pins pins,
        PeerIdentityDocument document,
        out IReadOnlyDictionary<string, PeerKeyAnnouncements.Admitted> admitted) =>
        Unannounced(address, pins.InUse, pins.RetiredIds, document, out admitted);

    private static readonly IReadOnlyDictionary<string, PeerKeyAnnouncements.Admitted> NoneAdmitted =
        new Dictionary<string, PeerKeyAnnouncements.Admitted>();

    private static IReadOnlyDictionary<string, PeerKeyAnnouncements.Admitted> Claimed(PeerIdentityDocument? document) =>
        document is not null && PeerAddress.TryNormalize(document.Address, out var address)
            ? PeerKeyAnnouncements.Claimed(address, document.KeyAnnouncements)
            : NoneAdmitted;

    /// <summary>
    /// Stores the keys of a document that an owner or the operator accepted and that the peer has
    /// no row for, each under the key the document says announced it, and with them the keys the
    /// document says led there, retired. So a block made later on any of those reaches the peer.
    /// </summary>
    private static async Task PinAcceptedAsync(
        NocturneDbContext db,
        Guid peerId,
        PeerIdentityDocument document,
        IReadOnlyDictionary<string, PeerKeyAnnouncements.Admitted> lineage,
        DateTime now,
        CancellationToken ct)
    {
        var listed = document.Keys.Select(k => k.Kid).ToHashSet();
        foreach (var key in document.Keys)
            await PinKeyAsync(db, peerId, key, lineage.GetValueOrDefault(key.Kid)?.UnderKeyId, retired: false, now, ct);
        foreach (var (keyId, key) in lineage.Where(a => !listed.Contains(a.Key)))
            await PinKeyAsync(db, peerId, key.Key, key.UnderKeyId, retired: true, now, ct);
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
        var admitted = NoneAdmitted;
        var unannounced = document is null ? [] : Unannounced(row.Address, pins, document, out admitted);

        if (await admission.JudgeAsync(db, row.Address, KeysThatCount(row, document, admitted), ct) is { } refused)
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
            return await SuspendAsync(db, row.Id, PeerSuspensionReason.RetiredKeyReturned, now, ct);

        var listed = document.Keys.Select(k => k.Kid).ToList();
        await RetireKeysNotInAsync(db, row.Id, listed, now, ct);
        foreach (var (keyId, key) in admitted.Where(a => !pins.KnownIds.Contains(a.Key)))
            await PinKeyAsync(db, row.Id, key.Key, key.UnderKeyId, retired: !listed.Contains(keyId), now, ct);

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

    /// <summary>
    /// Stores a key the peer has no row for, under the key that announced it.
    /// <paramref name="retired"/> is for a key that only led to another: it is kept for the lineage
    /// and never verifies anything.
    /// </summary>
    private static Task PinKeyAsync(
        NocturneDbContext db, Guid peerId, PeerJwk key, string? underKeyId, bool retired, DateTime now, CancellationToken ct)
    {
        DateTime? retiredAt = retired ? now : null;
        return db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO peer_keys (id, peer_id, key_id, algorithm, public_jwk, pinned_at, announced_under_key_id, retired_at, sys_created_at)
            VALUES ({Guid.CreateVersion7()}, {peerId}, {key.Kid}, {key.Alg}, {JsonSerializer.Serialize(key)}, {now}, {underKeyId}, {retiredAt}, {now})
            ON CONFLICT (peer_id, key_id) DO NOTHING
            """,
            ct);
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
        if (await admission.JudgeAsync(db, address, KeysThatCount(row, null, NoneAdmitted), ct) is { } refused)
            return PeerLookup.Refused(refused);
        if (row is null)
            return PeerLookup.Refused(PeerRefusal.Unknown);
        if (row.SuspendedAt is not null)
            return PeerLookup.Refused(PeerRefusal.Suspended);
        if (PeerProtocol.Negotiate(row.ProtocolVersions) is not { } version)
            return PeerLookup.Refused(PeerRefusal.IncompatibleProtocol);

        return new PeerLookup(new Peer(row.Id, row.Address, version, new Pins(row).InUse), null);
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

    /// <summary>The keys stored for a peer: those in use, and those retired.</summary>
    private sealed class Pins(PeerEntity row)
    {
        public IReadOnlyList<PeerJwk> InUse { get; } =
            row.Keys.Where(k => k.RetiredAt == null).OrderBy(k => k.PinnedAt).Select(k => Parse(k.PublicJwk)).ToList();

        public IReadOnlyList<string> InUseIds => InUse.Select(k => k.Kid).ToList();

        public IReadOnlySet<string> RetiredIds { get; } =
            row.Keys.Where(k => k.RetiredAt != null).Select(k => k.KeyId).ToHashSet();

        /// <summary>Every key the peer has a row for, in use or retired.</summary>
        public IReadOnlyList<PeerJwk> Known { get; } = row.Keys.Select(k => Parse(k.PublicJwk)).ToList();

        public IReadOnlySet<string> KnownIds { get; } = row.Keys.Select(k => k.KeyId).ToHashSet();
    }
}

/// <summary>What <c>PeerDirectory</c> reads of a peer's row to lock it and to tell whether it changed.</summary>
internal sealed class PeerRowRevision
{
    public Guid Id { get; set; }

    public string Revision { get; set; } = string.Empty;
}
