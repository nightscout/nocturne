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
