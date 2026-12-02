using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Models.Peers;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Models.Peers;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Peers;

/// <summary>
/// The servers this one has linked with (<c>peers</c>, <c>peer_keys</c>), and the only place one is
/// looked up, pinned or refreshed. Each of those judges the address against the operator's policy
/// first, so nothing that holds a <see cref="Peer"/> got it past the policy.
/// </summary>
/// <remarks>
/// A peer is its address and the keys pinned for it. The keys change in two ways only:
/// <list type="bullet">
/// <item><see cref="PinAsync"/>, when a site owner approves a link with a server that is new or
/// suspended: the keys of the document they approved become the pins, and a suspension ends. An
/// approval never replaces the pins of a peer in good standing, or any owner on this server could
/// re-pin a peer for every site that links to it.</item>
/// <item><see cref="ReconcileAsync"/>, when this server reads the peer's document again: a new key
/// is pinned only if a key already pinned announced it (<see cref="PeerKeyAnnouncements"/>), and a
/// pinned key the document no longer lists is retired. A document that names another address, or
/// holds a key nothing pinned announced, suspends the peer.</item>
/// </list>
/// Nothing else suspends a peer. A request that fails verification suspends nothing: anyone can
/// send one in a peer's name, and it would let them cut any link.
/// </remarks>
public class PeerDirectory(
    INocturneDbContextFactory contexts,
    IPlatformPolicyRepository policies,
    PeerAddressRules rules,
    PeerIdentity identity,
    TimeProvider time)
{
    /// <summary>
    /// Why the operator's policy refuses <paramref name="address"/>, or null when it admits it.
    /// Says nothing about whether the server is a peer yet.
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

    /// <summary>The peer at <paramref name="address"/>, if this server may deal with it now.</summary>
    public async Task<PeerLookup> FindAsync(string address, CancellationToken ct)
    {
        if (await JudgeAsync(address, ct) is { } refusal)
            return PeerLookup.Refused(refusal);

        PeerAddress.TryNormalize(address, out var normalized);
        await using var db = await contexts.CreatePlatformAsync(ct);
        return await ReadAsync(db, normalized!, ct);
    }

    /// <summary>
    /// Pins the keys of <paramref name="document"/> for the server at <paramref name="address"/>,
    /// which makes it a peer or ends its suspension. Call it only for a document a site owner
    /// approved: for a new or suspended server it trusts every key in it. For a peer that is not
    /// suspended it is <see cref="ReconcileAsync"/>.
    /// </summary>
    public async Task<PeerLookup> PinAsync(string address, PeerIdentityDocument document, CancellationToken ct)
    {
        if (await JudgeAsync(address, ct) is { } refusal)
            return PeerLookup.Refused(refusal);

        PeerAddress.TryNormalize(address, out var normalized);
        if (!PeerIdentityDocumentCheck.IsWellFormed(document) || !Names(document, normalized!))
            return PeerLookup.Refused(PeerRefusal.InvalidDocument);
        if (PeerProtocol.Negotiate(document.ProtocolVersions) is null)
            return PeerLookup.Refused(PeerRefusal.IncompatibleProtocol);

        if (await IsInGoodStandingAsync(normalized!, ct))
            return await ReconcileAsync(normalized!, document, ct);

        var now = time.GetUtcNow().UtcDateTime;
        var versions = document.ProtocolVersions.ToArray();
        var keyIds = document.Keys.Select(k => k.Kid).ToList();

        await using var db = await contexts.CreatePlatformAsync(ct);
        return await db.ExecuteInTransactionAsync(async token =>
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                INSERT INTO peers (id, address, first_linked_at, protocol_versions, sys_created_at, sys_updated_at)
                VALUES ({Guid.CreateVersion7()}, {normalized}, {now}, {versions}, {now}, {now})
                ON CONFLICT (address) DO NOTHING
                """,
                token);
            await db.Peers
                .Where(p => p.Address == normalized)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.SuspendedAt, (DateTime?)null)
                    .SetProperty(p => p.SuspensionReason, (PeerSuspensionReason?)null)
                    .SetProperty(p => p.ProtocolVersions, versions)
                    .SetProperty(p => p.SysUpdatedAt, now), token);

            var id = await db.Peers.Where(p => p.Address == normalized).Select(p => p.Id).SingleAsync(token);
            await RetireKeysNotInAsync(db, id, keyIds, now, token);
            foreach (var key in document.Keys)
            {
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    INSERT INTO peer_keys (id, peer_id, key_id, algorithm, public_jwk, pinned_at, sys_created_at)
                    VALUES ({Guid.CreateVersion7()}, {id}, {key.Kid}, {key.Alg}, {JsonSerializer.Serialize(key)}, {now}, {now})
                    ON CONFLICT (peer_id, key_id) DO UPDATE
                    SET retired_at = NULL, announced_under_key_id = NULL, pinned_at = EXCLUDED.pinned_at
                    """,
                    token);
            }

            return await ReadAsync(db, normalized!, token);
        }, ct: ct);
    }

    /// <summary>
    /// Brings a peer's pins up to <paramref name="document"/>, which this server just read from the
    /// peer's address, or suspends the peer when the document shows a change nothing announced.
    /// The rule is on <see cref="PeerDirectory"/>.
    /// </summary>
    public async Task<PeerLookup> ReconcileAsync(string address, PeerIdentityDocument document, CancellationToken ct)
    {
        if (await JudgeAsync(address, ct) is { } refusal)
            return PeerLookup.Refused(refusal);
        if (!PeerIdentityDocumentCheck.IsWellFormed(document))
            return PeerLookup.Refused(PeerRefusal.InvalidDocument);

        PeerAddress.TryNormalize(address, out var normalized);
        var now = time.GetUtcNow().UtcDateTime;

        await using var db = await contexts.CreatePlatformAsync(ct);
        return await db.ExecuteInTransactionAsync(async token =>
        {
            var row = await db.Peers.AsNoTracking()
                .Include(p => p.Keys)
                .SingleOrDefaultAsync(p => p.Address == normalized, token);
            if (row is null)
                return PeerLookup.Refused(PeerRefusal.Unknown);
            if (row.SuspendedAt is not null)
                return PeerLookup.Refused(PeerRefusal.Suspended);

            var pinned = row.Keys.Where(k => k.RetiredAt == null).Select(k => Parse(k.PublicJwk)).ToList();
            if (UnannouncedChange(normalized!, pinned, document, out var admitted) is { } reason)
            {
                await db.Peers
                    .Where(p => p.Id == row.Id)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(p => p.SuspendedAt, (DateTime?)now)
                        .SetProperty(p => p.SuspensionReason, (PeerSuspensionReason?)reason)
                        .SetProperty(p => p.SysUpdatedAt, now), token);
                return PeerLookup.Refused(PeerRefusal.Suspended);
            }

            await RetireKeysNotInAsync(db, row.Id, document.Keys.Select(k => k.Kid).ToList(), now, token);
            foreach (var key in document.Keys.Where(k => admitted.ContainsKey(k.Kid)))
            {
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    INSERT INTO peer_keys (id, peer_id, key_id, algorithm, public_jwk, pinned_at, announced_under_key_id, sys_created_at)
                    VALUES ({Guid.CreateVersion7()}, {row.Id}, {key.Kid}, {key.Alg}, {JsonSerializer.Serialize(key)}, {now}, {admitted[key.Kid].UnderKeyId}, {now})
                    ON CONFLICT (peer_id, key_id) DO UPDATE
                    SET retired_at = NULL, announced_under_key_id = EXCLUDED.announced_under_key_id, pinned_at = EXCLUDED.pinned_at
                    """,
                    token);
            }

            var versions = document.ProtocolVersions.ToArray();
            await db.Peers
                .Where(p => p.Id == row.Id)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.ProtocolVersions, versions)
                    .SetProperty(p => p.SysUpdatedAt, now), token);

            return await ReadAsync(db, normalized!, token);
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
        var rows = await db.Peers.AsNoTracking()
            .Include(p => p.Keys)
            .OrderBy(p => p.Address)
            .ToListAsync(ct);

        return rows
            .Select(p => new PeerSummary(
                p.Id,
                p.Address,
                blocked.Contains(p.Address) ? PeerStatus.Blocked
                    : p.SuspendedAt is not null ? PeerStatus.Suspended
                    : PeerStatus.Active,
                p.FirstLinkedAt,
                p.SuspendedAt,
                p.SuspensionReason,
                p.Keys.Where(k => k.RetiredAt == null).OrderBy(k => k.PinnedAt).Select(k => k.KeyId).ToList()))
            .ToList();
    }

    /// <summary>
    /// What in <paramref name="document"/> no key in <paramref name="pinned"/> accounts for, or null
    /// when every key in it is pinned or reached from a pinned key through
    /// <paramref name="admitted"/>.
    /// </summary>
    internal static PeerSuspensionReason? UnannouncedChange(
        string address,
        IReadOnlyList<PeerJwk> pinned,
        PeerIdentityDocument document,
        out IReadOnlyDictionary<string, PeerKeyAnnouncements.Admitted> admitted)
    {
        admitted = new Dictionary<string, PeerKeyAnnouncements.Admitted>();
        if (!Names(document, address))
            return PeerSuspensionReason.AddressChanged;

        var followed = PeerKeyAnnouncements.Follow(address, pinned, document.KeyAnnouncements);
        admitted = followed;
        var pinnedIds = pinned.Select(k => k.Kid).ToHashSet();
        return document.Keys.All(k => pinnedIds.Contains(k.Kid) || followed.ContainsKey(k.Kid))
            ? null
            : PeerSuspensionReason.KeyChanged;
    }

    private async Task<bool> IsInGoodStandingAsync(string address, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        return await db.Peers.AnyAsync(p => p.Address == address && p.SuspendedAt == null, ct);
    }

    private static bool Names(PeerIdentityDocument document, string address) =>
        PeerAddress.TryNormalize(document.Address, out var stated) && stated == address;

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
        if (row.SuspendedAt is not null)
            return PeerLookup.Refused(PeerRefusal.Suspended);
        if (PeerProtocol.Negotiate(row.ProtocolVersions) is not { } version)
            return PeerLookup.Refused(PeerRefusal.IncompatibleProtocol);

        return new PeerLookup(
            new Peer(
                row.Id,
                row.Address,
                version,
                row.Keys.Where(k => k.RetiredAt == null).Select(k => Parse(k.PublicJwk)).ToList()),
            null);
    }

    private static PeerJwk Parse(string json) =>
        JsonSerializer.Deserialize<PeerJwk>(json)
        ?? throw new InvalidOperationException("A pinned peer key has no public key.");
}
