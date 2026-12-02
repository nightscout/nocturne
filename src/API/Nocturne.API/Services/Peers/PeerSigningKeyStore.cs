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
/// secrets to be entered again). It is a Data Protection payload: the key ring is in the database
/// beside it and does not derive from the instance key. That keeps the key out of a read of this
/// table alone, as TOTP secrets are kept; it does not keep it from someone who holds the whole
/// database.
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
        var row = await SigningRowAsync(db, ct)
            ?? (await db.PeerSigningKeys.AnyAsync(ct)
                ? throw new InvalidOperationException("Every peer signing key of this server is retired.")
                : await AddAsync(db, announcedBy: null, ct));
        return new PeerSigningKey(Parse(row.PublicJwk), _protector.Unprotect(row.ProtectedPrivateKey));
    }

    /// <summary>
    /// What the identity document states about this server's keys. No keys when every one is
    /// retired; see <see cref="GetSigningKeyAsync"/>.
    /// </summary>
    public async Task<PeerPublishedKeys> GetPublishedAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        if (!await db.PeerSigningKeys.AnyAsync(ct))
            await AddAsync(db, announcedBy: null, ct);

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
    /// the document, so an older key is retired first.
    /// </exception>
    public async Task<PeerJwk> AnnounceNewKeyAsync(string address, CancellationToken ct)
    {
        var signer = await GetSigningKeyAsync(ct);
        await using var db = await contexts.CreatePlatformAsync(ct);
        if (await db.PeerSigningKeys.CountAsync(k => k.RetiredAt == null, ct) >= PeerIdentityDocumentCheck.MaxKeys)
            throw new InvalidOperationException("Retire a peer signing key before announcing another.");

        return Parse((await AddAsync(db, (signer, address), ct)).PublicJwk);
    }

    private static Task<PeerSigningKeyEntity?> SigningRowAsync(NocturneDbContext db, CancellationToken ct) =>
        db.PeerSigningKeys.AsNoTracking()
            .Where(k => k.RetiredAt == null)
            .OrderBy(k => k.Sequence)
            .FirstOrDefaultAsync(ct);

    /// <summary>
    /// Two processes that add a key at the same moment both take the next
    /// <see cref="PeerSigningKeyEntity.Sequence"/>; one insert lands and both read that row.
    /// </summary>
    private async Task<PeerSigningKeyEntity> AddAsync(
        NocturneDbContext db, (PeerSigningKey Signer, string Address)? announcedBy, CancellationToken ct)
    {
        var sequence = (await db.PeerSigningKeys.MaxAsync(k => (int?)k.Sequence, ct) ?? 0) + 1;
        var (privateKey, publicKey) = PeerJws.GenerateKey();
        var announcement = announcedBy is { } by
            ? PeerKeyAnnouncements.Sign(by.Signer.Pkcs8PrivateKey, by.Signer.KeyId, by.Address, publicKey, time.GetUtcNow())
            : null;

        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO peer_signing_keys (id, sequence, key_id, algorithm, public_jwk, protected_private_key, announcement)
            VALUES ({Guid.CreateVersion7()}, {sequence}, {publicKey.Kid}, {publicKey.Alg}, {JsonSerializer.Serialize(publicKey)}, {_protector.Protect(privateKey)}, {announcement})
            ON CONFLICT (sequence) DO NOTHING
            """,
            ct);

        return await db.PeerSigningKeys.AsNoTracking().SingleAsync(k => k.Sequence == sequence, ct);
    }

    private static PeerJwk Parse(string json) =>
        JsonSerializer.Deserialize<PeerJwk>(json)
        ?? throw new InvalidOperationException("A stored peer signing key has no public key.");
}
