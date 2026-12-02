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
/// looked up, pinned, refreshed, suspended, reviewed or reinstated. Each of those but the
/// operator's suspension judges the peer through <see cref="PeerAdmission"/> on the keys
/// <see cref="KeysThatCount"/> gives, so nothing that holds a <see cref="Peer"/> got it past the
/// operator's policy.
/// </summary>
/// <remarks>
/// A peer is its address and the keys held for it, one row for every site on this server. What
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
/// lists is retired. A key held as retired is never taken back and announces nothing.</item>
/// <item><see cref="SuspendAsync"/>, on the operator's word, whatever the peer's document shows
/// and however the peer stands.</item>
/// <item><see cref="ReinstateAsync"/>, when the operator has looked at what a suspended peer's
/// document shows now and accepts those keys. Only this ends a suspension, and only this brings a
/// retired key back into use. A site owner's approval does neither: the row is the whole
/// server's, and after a peer's address is taken over one owner could otherwise make every site
/// trust the new key. Accepting a peer's changed key for one site's link alone is the link's to
/// model (#4845) and is not built here.</item>
/// </list>
/// <para>
/// The keys held for a peer are the keys in use, the keys that were in use, the keys the peer's
/// announcements say led to one of those, and the keys the peer withdrew: those a key in use
/// announced that the document does not list (<see cref="PeerIdentityDocument.KeyAnnouncements"/>
/// has the rule). The last two kinds are held retired from the start. Every key held counts when
/// the operator's blocks are judged, so a peer's keys can always be traced back to the ones an
/// owner or the operator accepted, and a block on any key on the way reaches the peer. A peer has
/// at most <see cref="MaxKeysPerPeer"/> key rows.
/// </para>
/// <para>
/// One withdrawn key is not recorded: a key the operator's blocks reach at the moment its
/// announcement is read (<see cref="WithdrawnAsync"/>). It cannot come back while the block
/// stands, since a document that lists it, or a key it announced, is refused. Recorded, it would
/// block the peer again at the first refresh after the operator reinstated the peer past that
/// key, for as long as the peer's document carries the announcement, which a server never stops
/// publishing.
/// </para>
/// <para>
/// A refresh suspends a peer for one of four things in the document it read, each with its own
/// <see cref="PeerSuspensionReason"/>: it names another address; it lists a key this server holds
/// no row for and no key in use announced; it lists a key held as retired; it leads through more
/// keys than one peer may have. Nothing else in a document suspends, and a document the operator's
/// blocks refuse (<see cref="PeerRefusal.DocumentBlocked"/>) is not applied at all, so what it
/// shows is neither pinned nor a reason to suspend. A document asked for before the peer's row
/// last changed (<see cref="Held.Revision"/>) is not applied either: the row already holds a
/// newer answer. A request that fails verification suspends nothing: anyone can send one in a
/// peer's name, and it would let them cut any link.
/// </para>
/// <para>
/// Pin, refresh and reinstate judge and write in one transaction, with the peer's row locked and
/// under <see cref="PeerAdmission.HoldAsync"/>. Every signature is checked before that lock is
/// taken, against the row as it was read then, and the result is used only if the row has the same
/// revision under the lock. A lookup takes no lock, since every request a peer sends is one; it
/// judges what is stored at that moment, which is why the keys that announced a peer's keys are
/// stored and not only checked on the way in. A refresh stores only what a key in use signed.
/// What a document merely claims announced a key already held is never kept by a refresh, or
/// whoever answers at a peer's address could rewrite where its pinned keys came from. It is
/// judged with that document only for a held key that has no parent stored: a stored parent
/// stands, and a claim against it is not read. Such a claim is kept only where an owner or the
/// operator accepts the document itself, at a first pin and at a reinstatement.
/// </para>
/// </remarks>
public class PeerDirectory(
    INocturneDbContextFactory contexts, PeerAdmission admission, PeerIdentityClient client, TimeProvider time)
{
    /// <summary>
    /// The most key rows one peer may have. A first pin stores at most
    /// <see cref="PeerIdentityDocumentCheck.MaxKeys"/> listed keys and
    /// <see cref="PeerKeyAnnouncements.MaxPerDocument"/> announced ones, and each key the server
    /// announces after it adds one row, so a server that changes keys when it has to stays far below
    /// this and one that announces keys for the sake of it does not. Past it a refresh suspends the peer
    /// (<see cref="PeerSuspensionReason.KeyLimitReached"/>) and a reinstatement that would leave
    /// more is refused (<see cref="PeerRefusal.TooManyKeys"/>): dropping the oldest rows instead
    /// would take the peer out of reach of a block on one of them without anyone deciding so.
    /// </summary>
    public const int MaxKeysPerPeer = 256;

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
    /// refreshed as <see cref="ReconcileAsync"/> does, and one that is suspended or blocked is
    /// refused without being asked for its document.
    /// </summary>
    public async Task<PeerLookup> PinAsync(string address, CancellationToken ct)
    {
        if (!PeerAddress.TryNormalize(address, out var normalized))
            return PeerLookup.Refused(PeerRefusal.InvalidAddress);

        Held? before;
        await using (var unlocked = await contexts.CreatePlatformAsync(ct))
        {
            before = await LoadAsync(unlocked, normalized, forUpdate: false, ct);
            if (before is not null
                && (await LookupAsync(unlocked, normalized, before.Peer, ct)).Refusal is { } standing and not PeerRefusal.IncompatibleProtocol)
            {
                return PeerLookup.Refused(standing);
            }
        }

        var fetch = await client.FetchAsync(normalized, ct);
        if (Unusable(fetch) is { } refusal)
            return PeerLookup.Refused(refusal);

        var now = time.GetUtcNow().UtcDateTime;
        var document = fetch.Document;
        var meets = document is not null && PeerProtocol.Negotiate(document.ProtocolVersions) is not null;
        var appraisal = before is null ? null : Appraise(before, fetch);
        var announced = document is null
            ? NoneAdmitted
            : PeerKeyAnnouncements.Follow(normalized, document.Keys, document.KeyAnnouncements);
        var asNewPeer = KeysThatCount(null, document, announced);
        var lineage = new Lineage(null, announced, document);

        await using var db = await contexts.CreatePlatformAsync(ct);
        return await db.ExecuteInTransactionAsync(async token =>
        {
            await admission.HoldAsync(db, token);
            var refused = await admission.JudgeAsync(db, normalized, asNewPeer, token);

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
            {
                await StoreAcceptedAsync(
                    db, id, document!, lineage, await WithdrawnAsync(db, announced, asNewPeer, token), now, token);
            }

            return await LoadAsync(db, normalized, forUpdate: !made, token) switch
            {
                null => PeerLookup.Refused(
                    refused ?? (document is null ? PeerRefusal.InvalidDocument : PeerRefusal.IncompatibleProtocol)),
                var held when made => await LookupAsync(db, normalized, held.Peer, token),
                // To an owner the peer as it stands is the answer, whichever approval's document it stands by.
                var held => await RefreshLockedAsync(db, held, appraisal, now, token)
                    ?? await LookupAsync(db, normalized, held.Peer, token),
            };
        }, ct: ct);
    }

    /// <summary>
    /// Reads the identity document of the peer at <paramref name="address"/> again and brings its
    /// pins up to it, or suspends the peer. The rule is on <see cref="PeerDirectory"/>. A peer that
    /// does not answer, or answers with something that is not a document, is left as it was, and
    /// one that is blocked or suspended is not asked. <see cref="PeerRefusal.ChangedMeanwhile"/>
    /// when the peer's row changed while its document was being read: nothing was applied.
    /// </summary>
    public async Task<PeerLookup> ReconcileAsync(string address, CancellationToken ct)
    {
        if (!PeerAddress.TryNormalize(address, out var normalized))
            return PeerLookup.Refused(PeerRefusal.InvalidAddress);

        Held? before;
        await using (var unlocked = await contexts.CreatePlatformAsync(ct))
        {
            before = await LoadAsync(unlocked, normalized, forUpdate: false, ct);
            var known = await LookupAsync(unlocked, normalized, before?.Peer, ct);
            if (known.Refusal is { } unknown and not PeerRefusal.IncompatibleProtocol)
                return PeerLookup.Refused(unknown);
        }

        var fetch = await client.FetchAsync(normalized, ct);
        if (Unusable(fetch) is { } refusal)
            return PeerLookup.Refused(refusal);

        var now = time.GetUtcNow().UtcDateTime;
        var appraisal = Appraise(before!, fetch);

        await using var db = await contexts.CreatePlatformAsync(ct);
        return await db.ExecuteInTransactionAsync(async token =>
        {
            await admission.HoldAsync(db, token);
            return await LoadAsync(db, normalized, forUpdate: true, token) is { } held
                ? await RefreshLockedAsync(db, held, appraisal, now, token) ?? PeerLookup.Refused(PeerRefusal.ChangedMeanwhile)
                : PeerLookup.Refused(PeerRefusal.Unknown);
        }, ct: ct);
    }

    /// <summary><see cref="ReconcileAsync"/> for peer <paramref name="id"/>, when the operator asks for it.</summary>
    public async Task<PeerLookup> RefreshAsync(Guid id, CancellationToken ct)
    {
        string? address;
        await using (var db = await contexts.CreatePlatformAsync(ct))
            address = await db.Peers.Where(p => p.Id == id).Select(p => p.Address).SingleOrDefaultAsync(ct);

        return address is null ? PeerLookup.Refused(PeerRefusal.Unknown) : await ReconcileAsync(address, ct);
    }

    /// <summary>
    /// Suspends peer <paramref name="id"/> on the operator's word
    /// (<see cref="PeerSuspensionReason.ByOperator"/>). False when there is no such peer.
    /// </summary>
    /// <remarks>
    /// Judges nothing and reads no document, so it works on a peer the operator's blocks refuse,
    /// which no refresh suspends and which <see cref="ReinstateAsync"/> needs suspended. It writes
    /// the row whether or not the peer is suspended already, so the row's revision changes every
    /// time and a refresh or a reinstatement decided before it is not applied over it: an operator
    /// who suspends a peer is never overtaken by a reinstatement another began earlier.
    /// </remarks>
    public async Task<bool> SuspendAsync(Guid id, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;

        await using var db = await contexts.CreatePlatformAsync(ct);
        return await db.Peers
            .Where(p => p.Id == id)
            .ExecuteUpdateAsync(s => s
                .SetProperty(p => p.SuspendedAt, (DateTime?)now)
                .SetProperty(p => p.SuspensionReason, (PeerSuspensionReason?)PeerSuspensionReason.ByOperator)
                .SetProperty(p => p.SysUpdatedAt, now), ct) == 1;
    }

    /// <summary>
    /// What the identity document of peer <paramref name="id"/> shows now, beside what is held for
    /// it and what the operator blocked, or why that cannot be read.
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
        var lineage = new Lineage(row, presented, document);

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
            pins.InUseIds.Union(pins.RetiredIds).Union(served)
                .Where(keyId => lineage.Of([keyId]).Overlaps(rulings.BlockedKeyIds))
                .ToList()), null);
    }

    /// <summary>
    /// Ends the suspension of peer <paramref name="id"/> and pins the keys its identity document
    /// lists now, which must be exactly <paramref name="acceptedKeyIds"/>: the operator accepts the
    /// keys they were shown by <see cref="ReviewAsync"/>, not whatever the peer serves a moment later.
    /// </summary>
    /// <remarks>
    /// A reinstatement starts the peer's lineage over. What is judged is what will remain: the
    /// accepted keys and every key that announced one of them, by the rows already held, by the
    /// announcements a held key signed, and by what the document claims. The other keys held
    /// before do not count, so a peer whose earlier key is blocked is reinstated to a fresh key
    /// while the block stays, and one whose fresh key descends from the blocked key is not.
    /// Afterwards the peer's rows are the keys that were judged and the keys the accepted keys
    /// announced and the document does not list, which are recorded as withdrawn as on any reading
    /// of a document. Every other row is gone. A later document that lists a removed key therefore
    /// suspends the peer: for a key this server holds no row for
    /// (<see cref="PeerSuspensionReason.KeyChanged"/>), or for a withdrawn one
    /// (<see cref="PeerSuspensionReason.RetiredKeyReturned"/>).
    /// </remarks>
    public async Task<PeerLookup> ReinstateAsync(Guid id, IReadOnlyCollection<string> acceptedKeyIds, CancellationToken ct)
    {
        Held? before;
        await using (var unlocked = await contexts.CreatePlatformAsync(ct))
        {
            var known = await unlocked.Peers.Where(p => p.Id == id).Select(p => p.Address).SingleOrDefaultAsync(ct);
            before = known is null ? null : await LoadAsync(unlocked, known, forUpdate: false, ct);
        }

        if (before is null)
            return PeerLookup.Refused(PeerRefusal.Unknown);

        var address = before.Peer.Address;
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
        var presented = PeerKeyAnnouncements.Follow(address, new Pins(before.Peer).Known, document.KeyAnnouncements);
        var lineage = new Lineage(before.Peer, presented, document);
        var remaining = KeysThatCount(before.Peer, document, presented, startingOver: true);
        var announced = PeerKeyAnnouncements.Follow(
            address, document.Keys, document.KeyAnnouncements, remaining.Except(shown).ToHashSet());
        var held = before.Peer.Keys.ToDictionary(k => k.KeyId);
        var rows = remaining.Count(keyId => shown.Contains(keyId) || held.ContainsKey(keyId) || lineage.Key(keyId) is not null);
        var newlyTraced = remaining
            .Where(keyId => held.TryGetValue(keyId, out var key) && key.AnnouncedUnderKeyId is null && lineage.Under(keyId) is not null)
            .ToList();

        await using var db = await contexts.CreatePlatformAsync(ct);
        return await db.ExecuteInTransactionJudgedByCommitAsync(
            async token =>
            {
                await admission.HoldAsync(db, token);
                if (await LoadAsync(db, address, forUpdate: true, token) is not { } locked)
                    return PeerLookup.Refused(PeerRefusal.Unknown);
                if (locked.Revision != before.Revision)
                    return PeerLookup.Refused(PeerRefusal.ChangedMeanwhile);
                if (await admission.JudgeAsync(db, address, [], remaining, token) is { } refused)
                    return PeerLookup.Refused(refused);
                if (locked.Peer.SuspendedAt is null)
                    return PeerLookup.Refused(PeerRefusal.NotSuspended);

                var withdrawn = await WithdrawnAsync(db, announced, remaining, token);
                if (rows + withdrawn.Count > MaxKeysPerPeer)
                    return PeerLookup.Refused(PeerRefusal.TooManyKeys);

                var kept = remaining.Concat(withdrawn.Select(key => key.Key.Kid)).ToList();

                await db.Peers
                    .Where(p => p.Id == id)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(p => p.SuspendedAt, (DateTime?)null)
                        .SetProperty(p => p.SuspensionReason, (PeerSuspensionReason?)null)
                        .SetProperty(p => p.ProtocolVersions, versions)
                        .SetProperty(p => p.SysUpdatedAt, now), token);
                await db.PeerKeys.Where(k => k.PeerId == id && !kept.Contains(k.KeyId)).ExecuteDeleteAsync(token);
                await RetireKeysNotInAsync(db, id, shown, now, token);
                await db.PeerKeys
                    .Where(k => k.PeerId == id && k.RetiredAt != null && shown.Contains(k.KeyId))
                    .ExecuteUpdateAsync(s => s.SetProperty(k => k.RetiredAt, (DateTime?)null).SetProperty(k => k.PinnedAt, now), token);
                foreach (var keyId in newlyTraced)
                {
                    var under = lineage.Under(keyId);
                    await db.PeerKeys
                        .Where(k => k.PeerId == id && k.KeyId == keyId)
                        .ExecuteUpdateAsync(s => s.SetProperty(k => k.AnnouncedUnderKeyId, under), token);
                }

                await StoreAcceptedAsync(db, id, document, lineage, withdrawn, now, token);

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
    /// that says which they are: every key held for it, in use or retired, the keys
    /// <paramref name="document"/> lists, and for each of those every key that announced it, back
    /// to a key nothing announced. What announced what is read from the lineage stored with the
    /// peer's keys, from <paramref name="admitted"/>, and from what the document's own
    /// announcements say (<see cref="PeerKeyAnnouncements.Claimed"/>).
    /// </summary>
    /// <param name="row">The peer's row with all its keys, or null for a server that is not a peer.</param>
    /// <param name="document">The document being judged, or null when the peer is only looked up.</param>
    /// <param name="admitted">
    /// The keys the document's announcements admit, or none. One counts only where it led to a key
    /// that counts; a withdrawn key counts once it is a row, and <see cref="WithdrawnAsync"/> says
    /// which become one.
    /// </param>
    /// <param name="startingOver">
    /// For <see cref="ReinstateAsync"/>, whose remarks say why: the keys held count only where
    /// they announced a key the document lists.
    /// </param>
    internal static IReadOnlySet<string> KeysThatCount(
        PeerEntity? row,
        PeerIdentityDocument? document,
        IReadOnlyDictionary<string, PeerKeyAnnouncements.Admitted> admitted,
        bool startingOver = false)
    {
        IEnumerable<string> held = startingOver ? [] : row?.Keys.Select(k => k.KeyId) ?? [];
        return new Lineage(row, admitted, document).Of([.. held, .. document?.Keys.Select(k => k.Kid) ?? []]);
    }

    /// <summary>
    /// The ids of the keys <paramref name="document"/> lists that this server holds no row for and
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
        var followed = PeerKeyAnnouncements.Follow(address, inUse, document.KeyAnnouncements, retiredIds);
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

    /// <summary>
    /// What a fetched document means for a peer's row as it was read before any lock, so that no
    /// signature is checked under one. It holds only for a row that still has that revision.
    /// </summary>
    private static Appraisal Appraise(Held before, PeerIdentityFetch fetch)
    {
        var document = fetch.Document;
        var admitted = NoneAdmitted;
        var unannounced = document is null
            ? []
            : Unannounced(before.Peer.Address, new Pins(before.Peer), document, out admitted);

        return new Appraisal(
            before.Revision,
            document,
            unannounced,
            admitted,
            KeysThatCount(before.Peer, null, NoneAdmitted),
            KeysThatCount(before.Peer, document, admitted));
    }

    /// <summary>
    /// The withdrawn keys to record for a peer that passed judgment on <paramref name="counted"/>:
    /// the keys of <paramref name="announced"/>, which keys in use announced, that are not among
    /// <paramref name="counted"/> and so are neither listed nor on the way to a listed key, less
    /// those the operator's blocks reach. Why those are left out is on <see cref="PeerDirectory"/>.
    /// </summary>
    private async Task<List<PeerKeyAnnouncements.Admitted>> WithdrawnAsync(
        NocturneDbContext db,
        IReadOnlyDictionary<string, PeerKeyAnnouncements.Admitted> announced,
        IReadOnlySet<string> counted,
        CancellationToken ct)
    {
        var withdrawn = announced.Values.Where(key => !counted.Contains(key.Key.Kid)).ToList();
        if (withdrawn.Count == 0)
            return withdrawn;

        var blocked = await admission.BlockedAmongAsync(db, withdrawn.Select(key => key.Key.Kid).ToList(), ct);
        var announcedUnder = new Lineage(null, announced, null);
        return withdrawn.Where(key => !announcedUnder.Of([key.Key.Kid]).Overlaps(blocked)).ToList();
    }

    /// <summary>
    /// Stores the rows a peer lacks for the keys of a document that an owner or the operator
    /// accepted: each listed key, in use, and retired each key <paramref name="lineage"/> says led
    /// to one and each of <paramref name="withdrawn"/>. So a block made later on any of those
    /// reaches the peer.
    /// </summary>
    private static async Task StoreAcceptedAsync(
        NocturneDbContext db,
        Guid peerId,
        PeerIdentityDocument document,
        Lineage lineage,
        IReadOnlyList<PeerKeyAnnouncements.Admitted> withdrawn,
        DateTime now,
        CancellationToken ct)
    {
        var listed = document.Keys.Select(k => k.Kid).ToHashSet();
        foreach (var key in document.Keys)
            await PinKeyAsync(db, peerId, key, lineage.Under(key.Kid), retired: false, now, ct);
        foreach (var keyId in lineage.Of(listed).Where(keyId => !listed.Contains(keyId)))
        {
            if (lineage.Key(keyId) is { } key)
                await PinKeyAsync(db, peerId, key, lineage.Under(keyId), retired: true, now, ct);
        }

        foreach (var key in withdrawn)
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
    /// The refresh, with the peer's row locked and under <see cref="PeerAdmission.HoldAsync"/>.
    /// <paramref name="appraisal"/> is null when the peer had no row before the document was asked
    /// for. Null when the row is not the one the document was read for, and nothing was applied.
    /// </summary>
    private async Task<PeerLookup?> RefreshLockedAsync(
        NocturneDbContext db, Held held, Appraisal? appraisal, DateTime now, CancellationToken ct)
    {
        var row = held.Peer;
        if (appraisal is null || held.Revision != appraisal.Revision)
            return null;
        if (await admission.JudgeAsync(db, row.Address, appraisal.Held, appraisal.Counted, ct) is { } refused)
            return PeerLookup.Refused(refused);
        if (row.SuspendedAt is not null)
            return PeerLookup.Refused(PeerRefusal.Suspended);

        if (appraisal.Document is not { } document)
            return await SuspendLockedAsync(db, row.Id, PeerSuspensionReason.AddressChanged, now, ct);
        if (appraisal.Unannounced.Count > 0)
            return await SuspendLockedAsync(db, row.Id, PeerSuspensionReason.KeyChanged, now, ct);
        var retired = new Pins(row).RetiredIds;
        if (document.Keys.Any(k => retired.Contains(k.Kid)))
            return await SuspendLockedAsync(db, row.Id, PeerSuspensionReason.RetiredKeyReturned, now, ct);

        var arriving = appraisal.Admitted.Values
            .Where(key => appraisal.Counted.Contains(key.Key.Kid))
            .Concat(await WithdrawnAsync(db, appraisal.Admitted, appraisal.Counted, ct))
            .ToList();
        if (row.Keys.Count + arriving.Count > MaxKeysPerPeer)
            return await SuspendLockedAsync(db, row.Id, PeerSuspensionReason.KeyLimitReached, now, ct);

        var listed = document.Keys.Select(k => k.Kid).ToList();
        await RetireKeysNotInAsync(db, row.Id, listed, now, ct);
        foreach (var key in arriving)
            await PinKeyAsync(db, row.Id, key.Key, key.UnderKeyId, retired: !listed.Contains(key.Key.Kid), now, ct);

        var versions = document.ProtocolVersions.ToArray();
        await db.Peers
            .Where(p => p.Id == row.Id)
            .ExecuteUpdateAsync(s => s
                .SetProperty(p => p.ProtocolVersions, versions)
                .SetProperty(p => p.SysUpdatedAt, now), ct);

        return await LookupAsync(db, row.Address, (await LoadAsync(db, row.Address, forUpdate: false, ct))?.Peer, ct);
    }

    private static async Task<PeerLookup> SuspendLockedAsync(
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
    /// <paramref name="retired"/> is for a key that only led to another or that the peer withdrew:
    /// it is kept for the lineage and so that it does not come back, and never verifies anything.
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
    /// asked for under one revision is not applied to a row that has another. The keys are read
    /// after the revision, so a row that still has the revision has those keys: that holds only
    /// while whatever writes a peer's keys writes its row in the same transaction, which
    /// <c>PeerKeyWritersGuardTests</c> keeps.
    /// </param>
    private sealed record Held(PeerEntity Peer, string Revision);

    /// <param name="Revision">The revision of the row this was worked out against.</param>
    /// <param name="Document">The document read, or null when what was read names another address.</param>
    /// <param name="Unannounced">The listed keys that are a change nothing announced.</param>
    /// <param name="Admitted">The keys a key in use announced, which the peer has no row for.</param>
    /// <param name="Held">The keys the peer is judged with as it stands, whatever the document shows.</param>
    /// <param name="Counted">The keys the peer is judged with for this document.</param>
    private sealed record Appraisal(
        string Revision,
        PeerIdentityDocument? Document,
        IReadOnlyList<string> Unannounced,
        IReadOnlyDictionary<string, PeerKeyAnnouncements.Admitted> Admitted,
        IReadOnlySet<string> Held,
        IReadOnlySet<string> Counted);

    /// <summary>
    /// Which key announced which among the keys of one peer, as far as it is known: the lineage
    /// stored with the peer's keys says so first, then the announcements a held key signed, then
    /// what the document claims.
    /// </summary>
    private sealed class Lineage
    {
        private readonly Dictionary<string, string> _announcedUnder = [];
        private readonly Dictionary<string, PeerJwk> _announced = [];

        public Lineage(
            PeerEntity? row,
            IReadOnlyDictionary<string, PeerKeyAnnouncements.Admitted> admitted,
            PeerIdentityDocument? document)
        {
            var claimed = document is not null && PeerAddress.TryNormalize(document.Address, out var address)
                ? PeerKeyAnnouncements.Claimed(address, document.KeyAnnouncements)
                : NoneAdmitted;
            foreach (var (keyId, key) in claimed.Concat(admitted))
            {
                _announcedUnder[keyId] = key.UnderKeyId;
                _announced[keyId] = key.Key;
            }

            foreach (var key in row?.Keys.Where(k => k.AnnouncedUnderKeyId is not null) ?? [])
                _announcedUnder[key.KeyId] = key.AnnouncedUnderKeyId!;
        }

        /// <summary>The key that announced <paramref name="keyId"/>, or null when none is known to have.</summary>
        public string? Under(string keyId) => _announcedUnder.GetValueOrDefault(keyId);

        /// <summary>The key with id <paramref name="keyId"/> as an announcement carries it, or null.</summary>
        public PeerJwk? Key(string keyId) => _announced.GetValueOrDefault(keyId);

        /// <summary><paramref name="keyIds"/> and every key that announced one of them, however far back.</summary>
        public HashSet<string> Of(IEnumerable<string> keyIds)
        {
            var lineage = new HashSet<string>(keyIds);
            var pending = new Queue<string>(lineage);
            while (pending.TryDequeue(out var keyId))
            {
                if (_announcedUnder.TryGetValue(keyId, out var parent) && lineage.Add(parent))
                    pending.Enqueue(parent);
            }

            return lineage;
        }
    }

    /// <summary>The keys stored for a peer. A key is parsed only when something asks for it as a key.</summary>
    private sealed class Pins(PeerEntity row)
    {
        private IReadOnlyList<PeerJwk>? _inUse;
        private IReadOnlyList<PeerJwk>? _known;

        public IReadOnlyList<PeerJwk> InUse => _inUse ??=
            row.Keys.Where(k => k.RetiredAt == null).OrderBy(k => k.PinnedAt).Select(k => Parse(k.PublicJwk)).ToList();

        public IReadOnlyList<string> InUseIds { get; } =
            row.Keys.Where(k => k.RetiredAt == null).OrderBy(k => k.PinnedAt).Select(k => k.KeyId).ToList();

        public IReadOnlySet<string> RetiredIds { get; } =
            row.Keys.Where(k => k.RetiredAt != null).Select(k => k.KeyId).ToHashSet();

        /// <summary>Every key the peer has a row for, in use or retired.</summary>
        public IReadOnlyList<PeerJwk> Known => _known ??= row.Keys.Select(k => Parse(k.PublicJwk)).ToList();
    }
}

/// <summary>What <c>PeerDirectory</c> reads of a peer's row to lock it and to tell whether it changed.</summary>
internal sealed class PeerRowRevision
{
    public Guid Id { get; set; }

    public string Revision { get; set; } = string.Empty;
}
