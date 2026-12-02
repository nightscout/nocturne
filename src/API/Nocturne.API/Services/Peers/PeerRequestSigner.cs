using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Nocturne.API.Models.Peers;

namespace Nocturne.API.Services.Peers;

/// <summary>
/// What a signed request between servers states. Signed as a compact JWS and sent in
/// <see cref="PeerProtocol.RequestHeader"/>.
/// </summary>
public sealed record PeerRequestClaims
{
    /// <summary>The sending server's address.</summary>
    [JsonPropertyName("iss")]
    public string Iss { get; init; } = string.Empty;

    /// <summary>The receiving server's address. A request for one server is refused by every other.</summary>
    [JsonPropertyName("aud")]
    public string Aud { get; init; } = string.Empty;

    [JsonPropertyName("iat")]
    public long Iat { get; init; }

    [JsonPropertyName("exp")]
    public long Exp { get; init; }

    /// <summary>Unique to this request. The receiver accepts it once.</summary>
    [JsonPropertyName("jti")]
    public string Jti { get; init; } = string.Empty;

    /// <summary>The version of the protocol between servers the request is written in.</summary>
    [JsonPropertyName("ver")]
    public int Ver { get; init; }

    [JsonPropertyName("method")]
    public string Method { get; init; } = string.Empty;

    /// <summary>The request's path and query, percent-encoded as sent.</summary>
    [JsonPropertyName("path")]
    public string Path { get; init; } = string.Empty;

    /// <summary>SHA-256 of the request body, base64url. Of no bytes when there is no body.</summary>
    [JsonPropertyName("body_sha256")]
    public string BodySha256 { get; init; } = string.Empty;

    public static string Hash(ReadOnlySpan<byte> body) => Base64Url.EncodeToString(SHA256.HashData(body));
}

/// <summary>Signs a request this server sends to a peer.</summary>
public class PeerRequestSigner(PeerIdentity identity, PeerSigningKeyStore keys, TimeProvider time)
{
    /// <summary>
    /// Adds the signature header to <paramref name="request"/>, which must be addressed to
    /// <paramref name="peer"/>. Sign last: any later change to the method, the URL or the body
    /// makes the peer refuse it.
    /// </summary>
    /// <param name="peer">
    /// From <see cref="PeerDirectory.FindAsync"/>, which is where the operator's policy is enforced.
    /// </param>
    /// <exception cref="InvalidOperationException">This server has no address.</exception>
    /// <exception cref="ArgumentException">The request is not addressed to the peer.</exception>
    public async Task SignAsync(HttpRequestMessage request, Peer peer, CancellationToken ct)
    {
        if (request.RequestUri is not { IsAbsoluteUri: true } uri
            || !PeerAddress.TryNormalize(uri.GetLeftPart(UriPartial.Authority), out var target)
            || target != peer.Address)
        {
            throw new ArgumentException($"The request is not addressed to {peer.Address}.", nameof(request));
        }

        var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
        var token = await CreateTokenAsync(peer, request.Method.Method, uri.PathAndQuery, body, ct);

        request.Headers.Remove(PeerProtocol.RequestHeader);
        request.Headers.Add(PeerProtocol.RequestHeader, token);
    }

    /// <inheritdoc cref="SignAsync"/>
    public async Task<string> CreateTokenAsync(
        Peer peer, string method, string pathAndQuery, ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        var address = identity.Address
            ?? throw new InvalidOperationException("This server has no address, so it cannot sign a request to a peer.");
        var key = await keys.GetSigningKeyAsync(ct);
        var now = time.GetUtcNow();

        return PeerJws.Sign(key.Pkcs8PrivateKey, key.KeyId, PeerProtocol.RequestTokenType, new PeerRequestClaims
        {
            Iss = address,
            Aud = peer.Address,
            Iat = now.ToUnixTimeSeconds(),
            Exp = (now + PeerProtocol.RequestLifetime).ToUnixTimeSeconds(),
            Jti = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16)),
            Ver = peer.ProtocolVersion,
            Method = method.ToUpperInvariant(),
            Path = pathAndQuery,
            BodySha256 = PeerRequestClaims.Hash(body.Span),
        });
    }
}
