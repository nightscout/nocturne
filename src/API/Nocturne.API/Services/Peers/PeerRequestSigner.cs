using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nocturne.API.Models.Peers;

namespace Nocturne.API.Services.Peers;

/// <summary>
/// What a signed request between servers states. Signed as a compact JWS and sent in
/// <see cref="PeerProtocol.RequestHeader"/>.
/// </summary>
/// <remarks>
/// The claims of a protocol version are a closed set: a receiver refuses a request that carries one
/// it does not know (<see cref="Unknown"/>), so a claim that narrows what a request may do is never
/// dropped unread by an older server. A new claim therefore comes with a new protocol version. The
/// sender writes <see cref="Ver"/> as the newest version both servers state in their identity
/// documents, and writes only that version's claims.
/// </remarks>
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

    /// <summary>The request's path and query in the form <see cref="PeerRequestTarget"/> gives them.</summary>
    [JsonPropertyName("path")]
    public string Path { get; init; } = string.Empty;

    /// <summary>SHA-256 of the request body, base64url. Of no bytes when there is no body.</summary>
    [JsonPropertyName("body_sha256")]
    public string BodySha256 { get; init; } = string.Empty;

    /// <summary>The request's <c>Content-Type</c> header as sent, absent when it has none.</summary>
    [JsonPropertyName("content_type")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ContentType { get; init; }

    /// <summary>
    /// The site on the receiving server the request acts on, absent when it acts on none. Requests
    /// between servers go to the receiving server's address, never to a site's host, so this claim
    /// and not the host is what says which site.
    /// </summary>
    /// <remarks>
    /// The receiving server's own id of the site, which it gave the sender when the link was made:
    /// a UUID in lower-case hyphenated form, 36 characters (<see cref="IsId"/>). Not the site's
    /// subdomain, which its owner can change, nor any name the sender chose. The receiver resolves
    /// it against its own rows and trusts nothing about how the sender writes it.
    /// </remarks>
    [JsonPropertyName("site")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Site { get; init; }

    /// <summary>The account on the sending server the request acts as, absent when it acts as none.</summary>
    /// <remarks>
    /// The sending server's id of the account, in the same form as <see cref="Site"/>. It is an
    /// opaque key to the receiver, which looks up the account it keeps for that follower by the
    /// peer and this id, and takes no name, address or role from the request.
    /// </remarks>
    [JsonPropertyName("act")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Act { get; init; }

    /// <summary>The claims that are none of the above.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Unknown { get; init; }

    public static string Hash(ReadOnlySpan<byte> body) => Base64Url.EncodeToString(SHA256.HashData(body));

    /// <summary>
    /// Whether <paramref name="text"/> is an id as <see cref="Site"/> and <see cref="Act"/> carry
    /// one: a UUID written the one way <see cref="Guid.ToString()"/> writes it.
    /// </summary>
    public static bool IsId(string text) =>
        Guid.TryParseExact(text, "D", out var id) && id.ToString() == text;
}

/// <summary>A request this server is about to send to a peer, as it will be signed.</summary>
/// <param name="Method">The HTTP method, which is signed in upper case.</param>
/// <param name="PathAndQuery">The path and query, percent-encoded as they will be sent.</param>
/// <param name="Body">The bytes of the body as they will be sent; empty for none.</param>
/// <param name="ContentType">The <c>Content-Type</c> header as it will be sent, or null for none.</param>
/// <param name="Site">The site on the peer the request acts on, or null for none.</param>
/// <param name="ActingAccount">The account on this server the request acts as, or null for none.</param>
public sealed record PeerOutboundRequest(
    string Method,
    string PathAndQuery,
    ReadOnlyMemory<byte> Body = default,
    string? ContentType = null,
    Guid? Site = null,
    Guid? ActingAccount = null);

/// <summary>Signs a request this server sends to a peer.</summary>
public class PeerRequestSigner(PeerIdentity identity, PeerSigningKeyStore keys, TimeProvider time)
{
    /// <summary>
    /// Adds the signature header to <paramref name="request"/>, which must be addressed to
    /// <paramref name="peer"/>'s address and to no other host. Sign last: any later change to the
    /// method, the URL, the content type or the body makes the peer refuse it.
    /// </summary>
    /// <param name="request">The request to sign, with its body set. A signature header it already has is replaced.</param>
    /// <param name="peer">
    /// From <see cref="PeerDirectory.FindAsync"/>, which is where the operator's policy is enforced.
    /// </param>
    /// <param name="site">The site on the peer the request acts on, or null for none.</param>
    /// <param name="actingAccount">The account on this server the request acts as, or null for none.</param>
    /// <param name="ct">Stops the reads of the body and of the signing key.</param>
    /// <exception cref="InvalidOperationException">This server has no address.</exception>
    /// <exception cref="ArgumentException">The request is not addressed to the peer.</exception>
    public async Task SignAsync(
        HttpRequestMessage request, Peer peer, Guid? site = null, Guid? actingAccount = null, CancellationToken ct = default)
    {
        if (request.RequestUri is not { IsAbsoluteUri: true } uri
            || !PeerAddress.TryNormalize(uri.GetLeftPart(UriPartial.Authority), out var target)
            || target != peer.Address)
        {
            throw new ArgumentException($"The request is not addressed to {peer.Address}.", nameof(request));
        }

        var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
        var token = await CreateTokenAsync(
            peer,
            new PeerOutboundRequest(
                request.Method.Method,
                uri.PathAndQuery,
                body,
                request.Content?.Headers.ContentType?.ToString(),
                site,
                actingAccount),
            ct);

        request.Headers.Remove(PeerProtocol.RequestHeader);
        request.Headers.Add(PeerProtocol.RequestHeader, token);
    }

    /// <inheritdoc cref="SignAsync"/>
    public async Task<string> CreateTokenAsync(Peer peer, PeerOutboundRequest request, CancellationToken ct)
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
            Method = request.Method.ToUpperInvariant(),
            Path = PeerRequestTarget.Canonical(request.PathAndQuery),
            BodySha256 = PeerRequestClaims.Hash(request.Body.Span),
            ContentType = string.IsNullOrEmpty(request.ContentType) ? null : request.ContentType,
            Site = request.Site?.ToString(),
            Act = request.ActingAccount?.ToString(),
        });
    }
}
