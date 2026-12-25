using System.Text.Json.Serialization;
using Nocturne.API.Models.Peers;

namespace Nocturne.API.Services.Peers;

/// <summary>
/// How a server changes its signing key without breaking the links pinned to the old one: the old
/// key signs a statement that the new key is the server's, and the server publishes the statement
/// in its identity document. What a reader may conclude from one is on
/// <see cref="PeerIdentityDocument.KeyAnnouncements"/>.
/// </summary>
public static class PeerKeyAnnouncements
{
    /// <summary>More than a document may hold; the rest are not read.</summary>
    public const int MaxPerDocument = 64;

    public static string Sign(
        ReadOnlySpan<byte> signerPkcs8PrivateKey, string signerKeyId, string address, PeerJwk announced, DateTimeOffset at) =>
        PeerJws.Sign(signerPkcs8PrivateKey, signerKeyId, PeerProtocol.KeyAnnouncementType, new Claims
        {
            Iss = address, Sub = announced.Kid, Jwk = announced, Iat = at.ToUnixTimeSeconds(),
        });

    /// <summary>
    /// The keys <paramref name="announcements"/> admit for the server at <paramref name="address"/>,
    /// starting from <paramref name="trusted"/>: a key is admitted when a trusted key, or a key
    /// already admitted, signed its announcement. Keyed by key id. A key in
    /// <paramref name="retired"/> is never admitted, so it announces nothing either, whichever
    /// trusted key once announced it.
    /// </summary>
    /// <remarks>
    /// Followed as a chain, so a server that last looked two key changes ago still reaches the
    /// current key through the one in between, which the document no longer lists. Each signature
    /// is checked once at most, so a document costs no more checks than it may hold announcements.
    /// </remarks>
    public static IReadOnlyDictionary<string, Admitted> Follow(
        string address, IEnumerable<PeerJwk> trusted, IEnumerable<string> announcements, IReadOnlyCollection<string>? retired = null)
    {
        var known = trusted.DistinctBy(k => k.Kid).ToDictionary(k => k.Kid);
        var admitted = new Dictionary<string, Admitted>();
        var pending = Read(address, announcements);
        if (retired is not null)
            pending.RemoveAll(a => retired.Contains(a.Payload.Sub));

        var progressed = true;
        while (progressed)
        {
            progressed = false;
            foreach (var announcement in pending.ToList())
            {
                var announced = announcement.Payload.Jwk!;
                if (known.ContainsKey(announced.Kid))
                {
                    pending.Remove(announcement);
                    continue;
                }

                if (!known.TryGetValue(announcement.KeyId, out var signer))
                    continue;

                // A key id names one key, so a signature that fails under it fails for good.
                pending.Remove(announcement);
                if (!PeerJws.Verify(signer, announcement))
                    continue;

                known[announced.Kid] = announced;
                admitted[announced.Kid] = new Admitted(announced, signer.Kid);
                progressed = true;
            }
        }

        return admitted;
    }

    /// <summary>
    /// What <paramref name="announcements"/> say announced what, with no signature checked: for
    /// each announced key, the key that the first of its announcements names as the signer. Keyed by
    /// key id.
    /// </summary>
    /// <remarks>
    /// Never a reason to trust a key. It is read where a block is judged: a server whose own
    /// document says a blocked key announced the key it shows is taken at its word, whether or not
    /// this server ever saw the blocked key and could check.
    /// <para>
    /// A key keeps one parent. A stored parent, then an announcement that verifies, goes before a
    /// claim (<c>PeerDirectory.Lineage</c>); among claims the first counts. To judge by every signer
    /// named would protect nothing more: the document is the server's own statement, and a server
    /// that wants to hide a blocked key leaves the announcement out. An operator who does not want
    /// to deal with a server blocks its address.
    /// </para>
    /// </remarks>
    public static IReadOnlyDictionary<string, Admitted> Claimed(string address, IEnumerable<string> announcements) =>
        Read(address, announcements)
            .GroupBy(a => a.Payload.Sub)
            .ToDictionary(g => g.Key, g => new Admitted(g.First().Payload.Jwk!, g.First().KeyId));

    /// <summary>The announcements that are ones, for this server, each for the key it carries.</summary>
    private static List<PeerJws.Parsed<Claims>> Read(string address, IEnumerable<string> announcements) =>
        announcements
            .Take(MaxPerDocument)
            .Select(a => PeerJws.TryRead<Claims>(a, PeerProtocol.KeyAnnouncementType, out var parsed) ? parsed : null)
            .OfType<PeerJws.Parsed<Claims>>()
            .Where(a => a.Payload.Iss == address && PeerJws.IsValid(a.Payload.Jwk) && a.Payload.Sub == a.Payload.Jwk.Kid)
            .ToList();

    /// <param name="Key">The announced key.</param>
    /// <param name="UnderKeyId">The key that signed its announcement, or that it says did.</param>
    public sealed record Admitted(PeerJwk Key, string UnderKeyId);

    internal sealed record Claims
    {
        /// <summary>The address of the server whose key this is.</summary>
        [JsonPropertyName("iss")]
        public string Iss { get; init; } = string.Empty;

        /// <summary>The announced key's id.</summary>
        [JsonPropertyName("sub")]
        public string Sub { get; init; } = string.Empty;

        [JsonPropertyName("jwk")]
        public PeerJwk? Jwk { get; init; }

        [JsonPropertyName("iat")]
        public long Iat { get; init; }
    }
}
