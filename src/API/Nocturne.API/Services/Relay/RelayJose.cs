using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nocturne.API.Services.Peers;

namespace Nocturne.API.Services.Relay;

/// <summary>A public P-256 key as the relay reads it: the members its RFC 7638 thumbprint covers.</summary>
public sealed record RelayPublicJwk
{
    [JsonPropertyName("kty")]
    public string Kty { get; init; } = "EC";

    [JsonPropertyName("crv")]
    public string Crv { get; init; } = "P-256";

    [JsonPropertyName("x")]
    public string X { get; init; } = string.Empty;

    [JsonPropertyName("y")]
    public string Y { get; init; } = string.Empty;

    /// <summary>The RFC 7638 thumbprint the relay knows the key by.</summary>
    public string Thumbprint() => PeerJws.Thumbprint(X, Y);
}

/// <summary>
/// This instance's relay key: the same ES256 primitive the peer protocol signs with
/// (<see cref="PeerJws"/>). The relay knows the instance by its RFC 7638 thumbprint (<c>cnf.jkt</c>).
/// </summary>
public sealed record RelayKey(RelayPublicJwk PublicJwk, string Thumbprint, byte[] Pkcs8PrivateKey)
{
    public static RelayKey Generate()
    {
        var (privateKey, publicKey) = PeerJws.GenerateKey();
        return new RelayKey(new RelayPublicJwk { X = publicKey.X, Y = publicKey.Y }, publicKey.Kid, privateKey);
    }

    public static RelayKey FromPrivateKey(byte[] pkcs8PrivateKey)
    {
        var publicKey = PeerJws.PublicKeyOf(pkcs8PrivateKey);
        return new RelayKey(new RelayPublicJwk { X = publicKey.X, Y = publicKey.Y }, publicKey.Kid, pkcs8PrivateKey);
    }
}

/// <summary>
/// The JOSE this instance and the relay exchange: the proof of possession on every request
/// (RFC 9449 shape) and the entitlement token the relay signs.
/// </summary>
/// <remarks>
/// Written against <see cref="ECDsa"/> as <see cref="PeerJws"/> is, so the algorithm is fixed here
/// and a token's own header never chooses how it is verified. The relay's key ids are its own, so
/// unlike <see cref="PeerJws"/> a <c>kid</c> is not required to be a thumbprint.
/// </remarks>
public static class RelayJose
{
    private const string Algorithm = "ES256";
    private const int CoordinateLength = 32;
    private const int SignatureLength = 2 * CoordinateLength;
    private const int MaxTokenLength = 8 * 1024;
    private const int MaxKeyIdLength = 128;

    private static readonly JsonSerializerOptions Wire = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// A proof for one request. <paramref name="target"/> is reduced to scheme, authority and path
    /// (the <c>htu</c> of RFC 9449 §4.2), with <c>wss</c> written as <c>https</c>. An entitlement
    /// token the request also carries is bound to the proof by <c>ath</c>.
    /// </summary>
    public static string CreateProof(RelayKey key, string method, Uri target, DateTimeOffset now, string? accessToken = null)
    {
        var header = JsonSerializer.SerializeToUtf8Bytes(
            new ProofHeader { Typ = RelayProtocol.ProofType, Alg = Algorithm, Jwk = key.PublicJwk }, Wire);
        var claims = JsonSerializer.SerializeToUtf8Bytes(new ProofClaims
        {
            Jti = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16)),
            Htm = method.ToUpperInvariant(),
            Htu = HtuOf(target),
            Iat = now.ToUnixTimeSeconds(),
            Ath = accessToken is null ? null : Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(accessToken))),
        }, Wire);

        var signingInput = $"{Base64Url.EncodeToString(header)}.{Base64Url.EncodeToString(claims)}";
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportPkcs8PrivateKey(key.Pkcs8PrivateKey, out _);
        var signature = ecdsa.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256);
        return $"{signingInput}.{Base64Url.EncodeToString(signature)}";
    }

    /// <summary>
    /// How long a client assertion lives. The relay accepts up to five minutes; one is sent the
    /// moment it is made.
    /// </summary>
    public static readonly TimeSpan ClientAssertionLifetime = TimeSpan.FromSeconds(60);

    /// <summary>
    /// A client assertion for the relay's sign-in token endpoint (RFC 7523, <c>private_key_jwt</c>):
    /// <c>iss</c> and <c>sub</c> are <paramref name="clientId"/>, the only audience is the sign-in
    /// issuer, and the <c>jti</c> is new each time, since the relay takes each one once.
    /// </summary>
    public static string CreateClientAssertion(RelayKey key, string clientId, string audience, DateTimeOffset now)
    {
        var header = JsonSerializer.SerializeToUtf8Bytes(new AssertionHeader { Typ = "JWT", Alg = Algorithm }, Wire);
        var claims = JsonSerializer.SerializeToUtf8Bytes(new AssertionClaims
        {
            Iss = clientId,
            Sub = clientId,
            Aud = audience,
            Jti = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16)),
            Iat = now.ToUnixTimeSeconds(),
            Exp = (now + ClientAssertionLifetime).ToUnixTimeSeconds(),
        }, Wire);

        var signingInput = $"{Base64Url.EncodeToString(header)}.{Base64Url.EncodeToString(claims)}";
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportPkcs8PrivateKey(key.Pkcs8PrivateKey, out _);
        var signature = ecdsa.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256);
        return $"{signingInput}.{Base64Url.EncodeToString(signature)}";
    }

    public static string HtuOf(Uri target)
    {
        var scheme = target.Scheme switch
        {
            "wss" => "https",
            "ws" => "http",
            _ => target.Scheme,
        };
        var builder = new UriBuilder(target) { Scheme = scheme, Query = string.Empty, Fragment = string.Empty };
        if (target.IsDefaultPort)
            builder.Port = -1;
        return builder.Uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);
    }

    /// <summary>
    /// Reads a compact JWS of type <paramref name="type"/> and, when <paramref name="keys"/> is given,
    /// checks its ES256 signature with the key held under its <c>kid</c>. Without keys the token is
    /// only decoded: for a token this instance checked before it stored it. The claims mean nothing
    /// when this is false. <paramref name="keyId"/> is set whenever the header names one, also when
    /// no key of that id is held, so the caller can fetch the keys again.
    /// </summary>
    public static bool TryRead<TClaims>(
        string? compact,
        string type,
        IReadOnlyDictionary<string, RelayPublicJwk>? keys,
        out string? keyId,
        [NotNullWhen(true)] out TClaims? claims)
        where TClaims : class
    {
        keyId = null;
        claims = null;
        if (string.IsNullOrEmpty(compact) || compact.Length > MaxTokenLength)
            return false;

        var parts = compact.Split('.');
        if (parts.Length != 3)
            return false;

        try
        {
            var header = JsonSerializer.Deserialize<TokenHeader>(Base64Url.DecodeFromChars(parts[0]), RelayProtocol.Reading);
            if (header is not { Alg: Algorithm } || header.Typ != type || header.Kid is not { Length: > 0 and <= MaxKeyIdLength })
                return false;

            keyId = header.Kid;
            if (keys is not null)
            {
                if (!keys.TryGetValue(header.Kid, out var jwk) || !TryImport(jwk, out var ecdsa))
                    return false;

                var signature = Base64Url.DecodeFromChars(parts[2]);
                bool verified;
                using (ecdsa)
                    verified = signature.Length == SignatureLength
                        && ecdsa.VerifyData(Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), signature, HashAlgorithmName.SHA256);
                if (!verified)
                    return false;
            }

            claims = JsonSerializer.Deserialize<TClaims>(Base64Url.DecodeFromChars(parts[1]), RelayProtocol.Reading);
            return claims is not null;
        }
        catch (FormatException)
        {
            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>The P-256 signing keys of a JWK set, by id. A key of any other kind is left out.</summary>
    public static IReadOnlyDictionary<string, RelayPublicJwk> ReadKeySet(string json)
    {
        var keys = new Dictionary<string, RelayPublicJwk>(StringComparer.Ordinal);
        var set = JsonSerializer.Deserialize<KeySet>(json, RelayProtocol.Reading);
        foreach (var key in set?.Keys ?? [])
        {
            if (key is { Kty: "EC", Crv: "P-256", Kid: { Length: > 0 and <= MaxKeyIdLength } kid, X: { } x, Y: { } y }
                && key.Use is null or "sig"
                && key.Alg is null or Algorithm)
            {
                var jwk = new RelayPublicJwk { X = x, Y = y };
                if (TryImport(jwk, out var ecdsa))
                {
                    ecdsa.Dispose();
                    keys[kid] = jwk;
                }
            }
        }

        return keys;
    }

    private static bool TryImport(RelayPublicJwk key, [NotNullWhen(true)] out ECDsa? ecdsa)
    {
        ecdsa = null;
        try
        {
            var x = Base64Url.DecodeFromChars(key.X);
            var y = Base64Url.DecodeFromChars(key.Y);
            if (x.Length != CoordinateLength || y.Length != CoordinateLength)
                return false;

            ecdsa = ECDsa.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = x, Y = y },
            });
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
        catch (CryptographicException)
        {
            return false;
        }
        catch (PlatformNotSupportedException)
        {
            // What Windows throws for a point that is not on the curve.
            return false;
        }
    }

    private sealed record ProofHeader
    {
        [JsonPropertyName("typ")]
        public required string Typ { get; init; }

        [JsonPropertyName("alg")]
        public required string Alg { get; init; }

        [JsonPropertyName("jwk")]
        public required RelayPublicJwk Jwk { get; init; }
    }

    private sealed record AssertionHeader
    {
        [JsonPropertyName("typ")]
        public required string Typ { get; init; }

        [JsonPropertyName("alg")]
        public required string Alg { get; init; }
    }

    private sealed record AssertionClaims
    {
        [JsonPropertyName("iss")]
        public required string Iss { get; init; }

        [JsonPropertyName("sub")]
        public required string Sub { get; init; }

        [JsonPropertyName("aud")]
        public required string Aud { get; init; }

        [JsonPropertyName("jti")]
        public required string Jti { get; init; }

        [JsonPropertyName("iat")]
        public long Iat { get; init; }

        [JsonPropertyName("exp")]
        public long Exp { get; init; }
    }

    private sealed record ProofClaims
    {
        [JsonPropertyName("jti")]
        public required string Jti { get; init; }

        [JsonPropertyName("htm")]
        public required string Htm { get; init; }

        [JsonPropertyName("htu")]
        public required string Htu { get; init; }

        [JsonPropertyName("iat")]
        public long Iat { get; init; }

        [JsonPropertyName("ath")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Ath { get; init; }
    }

    private sealed record TokenHeader
    {
        [JsonPropertyName("alg")]
        public string? Alg { get; init; }

        [JsonPropertyName("typ")]
        public string? Typ { get; init; }

        [JsonPropertyName("kid")]
        public string? Kid { get; init; }
    }

    private sealed record KeySet
    {
        [JsonPropertyName("keys")]
        public List<KeySetEntry>? Keys { get; init; }
    }

    private sealed record KeySetEntry
    {
        [JsonPropertyName("kty")]
        public string? Kty { get; init; }

        [JsonPropertyName("crv")]
        public string? Crv { get; init; }

        [JsonPropertyName("kid")]
        public string? Kid { get; init; }

        [JsonPropertyName("x")]
        public string? X { get; init; }

        [JsonPropertyName("y")]
        public string? Y { get; init; }

        [JsonPropertyName("use")]
        public string? Use { get; init; }

        [JsonPropertyName("alg")]
        public string? Alg { get; init; }
    }
}
