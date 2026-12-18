using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Models.Peers;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Peers;

/// <param name="PublicKey">What other servers pin.</param>
/// <param name="Pkcs8PrivateKey">The private key, in the clear.</param>
public sealed record PeerSigningKey(PeerJwk PublicKey, byte[] Pkcs8PrivateKey)
{
    public string KeyId => PublicKey.Kid;
}

/// <param name="Keys">The keys in use, oldest first.</param>
/// <param name="Announcements">The newest key announcements the server has made, newest first.</param>
public sealed record PeerPublishedKeys(IReadOnlyList<PeerJwk> Keys, IReadOnlyList<string> Announcements);

/// <summary>
/// The keys this server signs with when it speaks to another server (<c>peer_signing_keys</c>). The
/// first is made the first time one is needed.
/// </summary>
/// <remarks>
/// Other servers pin these keys, so one that is lost breaks every link until each owner approves
/// again. The private key is therefore not encrypted with the instance key, which an operator can
/// change or lose (<see cref="Platform.InstanceKey.InstanceKeyChangeService"/> can only ask for such
/// secrets to be entered again). It is a Data Protection payload, as TOTP secrets are, and the key
/// ring is encrypted with <see cref="Infrastructure.Data.Security.KeyRingSecret"/>, which is kept
/// outside the database, when <c>DATA_PROTECTION_KEY</c> is set. Someone who holds the database or a
/// backup of it without that secret cannot read the key. On an install with no secret the ring is
/// stored unencrypted, and they can.
/// <para>
/// The server signs with its oldest key in use. A new key is published first, announced by the
/// signing key, and signs only once the older one is retired, so a peer has the time between the
/// two steps to learn it. Retiring a key is final: a peer that saw a key go never takes it back.
/// </para>
/// </remarks>
public class PeerSigningKeyStore(
    INocturneDbContextFactory contexts, IDataProtectionProvider dataProtection, TimeProvider time)
{
    /// <summary>Never change this string: every stored private key is protected under it.</summary>
    public const string Purpose = "Nocturne.Peer.SigningKey";

    private readonly IDataProtector _protector = dataProtection.CreateProtector(Purpose);

    /// <summary>The key this server signs with now. A server that has never had a key gets its first.</summary>
    /// <exception cref="System.Security.Cryptography.CryptographicException">
    /// The Data Protection key ring no longer reads the stored key.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// Every key this server has had is retired. A key made now would be one nothing announced, and
    /// every peer would take this server for a changed identity, so none is made.
    /// </exception>
    public async Task<PeerSigningKey> GetSigningKeyAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        var row = await SigningRowAsync(db, ct);
        if (row is null)
        {
            // Read again after the attempt, whatever it did: another process may have made the
            // first key between the read above and the insert.
            await TryAddAsync(db, announcedBy: null, ct);
            row = await SigningRowAsync(db, ct)
                ?? throw new InvalidOperationException("Every peer signing key of this server is retired.");
        }

        return new PeerSigningKey(Parse(row.PublicJwk), _protector.Unprotect(row.ProtectedPrivateKey));
    }

    /// <summary>
    /// What the identity document states about this server's keys. No keys when every one is
    /// retired; see <see cref="GetSigningKeyAsync"/>.
    /// </summary>
    public async Task<PeerPublishedKeys> GetPublishedAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        if (await SigningRowAsync(db, ct) is null)
            await TryAddAsync(db, announcedBy: null, ct);

        var rows = await db.PeerSigningKeys.AsNoTracking()
            .OrderBy(k => k.Sequence)
            .Select(k => new { k.PublicJwk, k.Announcement, k.RetiredAt })
            .ToListAsync(ct);

        // A peer reads only so many, and the newest are the ones that lead to a key in use. A peer
        // that last looked more key changes ago than this finds no path from its pin and is
        // suspended, which its operator lifts after looking.
        return new PeerPublishedKeys(
            rows.Where(r => r.RetiredAt == null).Select(r => Parse(r.PublicJwk)).ToList(),
            rows.Select(r => r.Announcement).OfType<string>().Reverse().Take(PeerKeyAnnouncements.MaxPerDocument).ToList());
    }

    /// <summary>
    /// Makes a new key and publishes it with an announcement signed by the signing key. The server
    /// at <paramref name="address"/> keeps signing with the older key.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// As many keys are in use as an identity document may list. One more and no server would read
    /// the document. Nothing in this release retires a key, so nothing announces this many. Or
    /// every key was retired while this ran, as for <see cref="GetSigningKeyAsync"/>.
    /// </exception>
    public async Task<PeerJwk> AnnounceNewKeyAsync(string address, CancellationToken ct)
    {
        var signer = await GetSigningKeyAsync(ct);
        await using var db = await contexts.CreatePlatformAsync(ct);
        if (await TryAddAsync(db, (signer, address), ct) is { } added)
            return added;

        // Nothing was added: the limit was reached, every key was retired since the signing key was
        // read, or another process announced a key at the same moment, under the same signing key,
        // and that key is the one announced.
        var rows = await db.PeerSigningKeys.AsNoTracking()
            .Where(k => k.RetiredAt == null)
            .OrderBy(k => k.Sequence)
            .Select(k => k.PublicJwk)
            .ToListAsync(ct);
        return rows.Count switch
        {
            0 => throw new InvalidOperationException("Every peer signing key of this server is retired."),
            >= PeerIdentityDocumentCheck.MaxKeys => throw new InvalidOperationException(
                "This server has as many peer signing keys in use as an identity document may list."),
            _ => Parse(rows[^1]),
        };
    }

    private static Task<PeerSigningKeyEntity?> SigningRowAsync(NocturneDbContext db, CancellationToken ct) =>
        db.PeerSigningKeys.AsNoTracking()
            .Where(k => k.RetiredAt == null)
            .OrderBy(k => k.Sequence)
            .FirstOrDefaultAsync(ct);

    /// <summary>
    /// Adds a key, or adds nothing and returns null. The first key (<paramref name="announcedBy"/>
    /// null) is added only to a server that has none at all, an announced one only while fewer keys
    /// are in use than a document may list. One statement reads the condition and the next
    /// <see cref="PeerSigningKeyEntity.Sequence"/> together, and two processes that take the same
    /// sequence keep one row, so neither a second first key nor a key past the limit is made.
    /// </summary>
    private async Task<PeerJwk?> TryAddAsync(
        NocturneDbContext db, (PeerSigningKey Signer, string Address)? announcedBy, CancellationToken ct)
    {
        var (privateKey, publicKey) = PeerJws.GenerateKey();
        var id = Guid.CreateVersion7();
        var jwk = JsonSerializer.Serialize(publicKey);
        var sealedKey = _protector.Protect(privateKey);

        var added = announcedBy is { } by
            ? await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                INSERT INTO peer_signing_keys (id, sequence, key_id, algorithm, public_jwk, protected_private_key, announcement)
                SELECT {id}, max(sequence) + 1, {publicKey.Kid}, {publicKey.Alg}, {jwk}, {sealedKey},
                       {PeerKeyAnnouncements.Sign(by.Signer.Pkcs8PrivateKey, by.Signer.KeyId, by.Address, publicKey, time.GetUtcNow())}
                FROM peer_signing_keys
                HAVING count(*) FILTER (WHERE retired_at IS NULL) BETWEEN 1 AND {PeerIdentityDocumentCheck.MaxKeys - 1}
                ON CONFLICT (sequence) DO NOTHING
                """,
                ct)
            : await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                INSERT INTO peer_signing_keys (id, sequence, key_id, algorithm, public_jwk, protected_private_key)
                SELECT {id}, 1, {publicKey.Kid}, {publicKey.Alg}, {jwk}, {sealedKey}
                FROM peer_signing_keys
                HAVING count(*) = 0
                ON CONFLICT (sequence) DO NOTHING
                """,
                ct);

        return added == 1 ? publicKey : null;
    }

    private static PeerJwk Parse(string json) =>
        JsonSerializer.Deserialize<PeerJwk>(json)
        ?? throw new InvalidOperationException("A stored peer signing key has no public key.");
}
