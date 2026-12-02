using System.Text.Json.Serialization;

namespace Nocturne.API.Models.Peers;

/// <summary>
/// What a Nocturne server says about itself to another: where it is, the versions of the protocol
/// between servers it speaks, and the keys it signs with.
/// </summary>
/// <remarks>
/// Not signed as a whole. A server that reads it over TLS from the address it names has the same
/// assurance of who wrote it that a signature under the keys inside it would give, and a key added
/// later is vouched for on its own by an entry in <see cref="KeyAnnouncements"/>.
/// </remarks>
public sealed record PeerIdentityDocument
{
    /// <summary>The server's address, <c>https://host[:port]</c>. Every site on the server shares it.</summary>
    [JsonPropertyName("address")]
    public string Address { get; init; } = string.Empty;

    [JsonPropertyName("protocol_versions")]
    public IReadOnlyList<int> ProtocolVersions { get; init; } = [];

    /// <summary>The keys the server signs with now, as a JSON Web Key Set would list them.</summary>
    [JsonPropertyName("keys")]
    public IReadOnlyList<PeerJwk> Keys { get; init; } = [];

    /// <summary>
    /// One compact JWS for each key after the server's first, signed by the key before it, stating
    /// that the newer key is the server's. A server that pinned an earlier key follows them to the
    /// keys in <see cref="Keys"/>.
    /// </summary>
    /// <remarks>
    /// What a reader concludes from this list and <see cref="Keys"/> together is part of the
    /// protocol, and a release cannot change it without a new protocol version:
    /// <list type="bullet">
    /// <item>A key is the server's from the document that lists it. A reader takes a listed key it
    /// does not hold only when the announcements lead to it from a key the reader holds in use.</item>
    /// <item>A key that is not listed is retired for good, once a reader has seen it so: a key
    /// the reader held in use that a later document does not list, and a key that an announcement
    /// names, signed through a key the reader holds in use, and that the document does not list.
    /// Such a key either led to a listed key or was withdrawn. A document that lists it again
    /// shows a changed identity, not a planned key change
    /// (<see cref="Nocturne.Core.Models.Peers.PeerSuspensionReason.RetiredKeyReturned"/>), and an
    /// announcement it signed admits no key a reader does not already hold.</item>
    /// </list>
    /// So a server lists a key in the document that first announces it, never lists a key again
    /// after dropping it, and never announces a key under one it has dropped. A server goes on
    /// publishing the announcement of a key it withdrew, as it must for the keys that led to its
    /// current ones, and an announcement stays valid for as long as its signer is in use. A reader
    /// that passed over an announced key that is not listed would therefore take that key later
    /// from whoever holds it and can answer at the server's address.
    /// </remarks>
    [JsonPropertyName("key_announcements")]
    public IReadOnlyList<string> KeyAnnouncements { get; init; } = [];
}

/// <summary>An ECDSA P-256 public key as a JSON Web Key (RFC 7517).</summary>
public sealed record PeerJwk
{
    [JsonPropertyName("kty")]
    public string Kty { get; init; } = string.Empty;

    [JsonPropertyName("crv")]
    public string Crv { get; init; } = string.Empty;

    [JsonPropertyName("x")]
    public string X { get; init; } = string.Empty;

    [JsonPropertyName("y")]
    public string Y { get; init; } = string.Empty;

    /// <summary>The key's RFC 7638 thumbprint, so the id cannot name any other key.</summary>
    [JsonPropertyName("kid")]
    public string Kid { get; init; } = string.Empty;

    [JsonPropertyName("alg")]
    public string Alg { get; init; } = string.Empty;

    [JsonPropertyName("use")]
    public string Use { get; init; } = string.Empty;
}
