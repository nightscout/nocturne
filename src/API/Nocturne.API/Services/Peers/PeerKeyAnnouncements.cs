using System.Text.Json.Serialization;
using Nocturne.API.Models.Peers;

namespace Nocturne.API.Services.Peers;

/// <summary>
/// How a server changes its signing key without breaking the links pinned to the old one: the old
/// key signs a statement that the new key is the server's, and the server publishes the statement
/// in its identity document.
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
    /// already admitted, signed its announcement. Keyed by key id.
    /// </summary>
    /// <remarks>
    /// Followed as a chain, so a server that last looked two key changes ago still reaches the
    /// current key through the one in between, which the document no longer lists.
    /// </remarks>
    public static IReadOnlyDictionary<string, Admitted> Follow(
        string address, IEnumerable<PeerJwk> trusted, IEnumerable<string> announcements)
    {
        var known = trusted.DistinctBy(k => k.Kid).ToDictionary(k => k.Kid);
        var admitted = new Dictionary<string, Admitted>();
        var pending = Read(address, announcements);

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
                }
                else if (known.TryGetValue(announcement.KeyId, out var signer) && PeerJws.Verify(signer, announcement))
                {
                    known[announced.Kid] = announced;
                    admitted[announced.Kid] = new Admitted(announced, signer.Kid);
                    pending.Remove(announcement);
                    progressed = true;
                }
            }
        }

        return admitted;
    }

    /// <summary>
    /// What <paramref name="announcements"/> say announced what, with no signature checked: for
    /// each announced key, the key its announcement names as the signer. Keyed by key id.
    /// </summary>
    /// <remarks>
    /// Never a reason to trust a key. It is read where a block is judged: a server whose own
    /// document says a blocked key announced the key it shows is taken at its word, whether or not
    /// this server ever saw the blocked key and could check.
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
