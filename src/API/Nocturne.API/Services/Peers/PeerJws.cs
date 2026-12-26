using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nocturne.API.Models.Peers;

namespace Nocturne.API.Services.Peers;

/// <summary>
/// The one signature scheme servers use with each other: a compact JWS (RFC 7515) under ES256,
/// ECDSA on P-256 with SHA-256.
/// </summary>
/// <remarks>
/// ES256 because every JOSE library reads it and the runtime has it on every platform; the runtime
/// has no Ed25519. Written against <see cref="ECDsa"/> directly so the algorithm is fixed here: a
/// token's own header never chooses how it is verified.
/// </remarks>
public static class PeerJws
{
    public const string Algorithm = "ES256";

    /// <summary>The length of a key id: a SHA-256 thumbprint in base64url.</summary>
    public const int KeyIdLength = 43;

    private const string KeyType = "EC";
    private const string Curve = "P-256";
    private const string SignatureUse = "sig";
    private const int CoordinateLength = 32;
    private const int SignatureLength = 2 * CoordinateLength;

    /// <summary>Writes <c>+</c> and <c>/</c> as themselves, as other JOSE implementations do.</summary>
    private static readonly JsonSerializerOptions Wire = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// How anything another server wrote is read: a member named twice is refused, since two
    /// readers could each take a different one.
    /// </summary>
    public static readonly JsonSerializerOptions Reading = new() { AllowDuplicateProperties = false };

    /// <summary><see cref="Reading"/>, and a member the type does not have is refused.</summary>
    public static readonly JsonSerializerOptions ReadingClosed = new()
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    /// <summary>Longer input is refused unread.</summary>
    public const int MaxCompactLength = 8 * 1024;

    /// <summary>A new P-256 key: its PKCS#8 private key and its public JWK.</summary>
    public static (byte[] Pkcs8PrivateKey, PeerJwk PublicKey) GenerateKey()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return (ecdsa.ExportPkcs8PrivateKey(), PublicKeyOf(ecdsa));
    }

    public static PeerJwk PublicKeyOf(ReadOnlySpan<byte> pkcs8PrivateKey)
    {
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportPkcs8PrivateKey(pkcs8PrivateKey, out _);
        return PublicKeyOf(ecdsa);
    }

    private static PeerJwk PublicKeyOf(ECDsa ecdsa)
    {
        var point = ecdsa.ExportParameters(includePrivateParameters: false).Q;
        var x = Base64Url.EncodeToString(point.X);
        var y = Base64Url.EncodeToString(point.Y);
        return new PeerJwk
        {
            Kty = KeyType,
            Crv = Curve,
            X = x,
            Y = y,
            Kid = Thumbprint(x, y),
            Alg = Algorithm,
            Use = SignatureUse,
        };
    }

    /// <summary>
    /// Whether <paramref name="key"/> is a P-256 signing key whose id is its own thumbprint. A key
    /// that fails is never stored and never verifies anything.
    /// </summary>
    /// <remarks>
    /// The coordinates must be in the one base64url form their bytes encode to, so a key has one
    /// thumbprint and so one id, whoever wrote it down. Every member is one fixed value or of a
    /// fixed length, so a key another server wrote is stored at a size this server chose.
    /// </remarks>
    public static bool IsValid([NotNullWhen(true)] PeerJwk? key)
    {
        if (key is not { Kty: KeyType, Crv: Curve, Alg: Algorithm, Use: SignatureUse or "" }
            || !TryImport(key, out var ecdsa))
        {
            return false;
        }

        ecdsa.Dispose();
        return key.Kid == Thumbprint(key.X, key.Y);
    }

    /// <summary>
    /// Whether <paramref name="text"/> has the shape of a key id: the 43 base64url characters 32
    /// bytes encode to, and nothing around them.
    /// </summary>
    public static bool IsKeyId(string? text) =>
        text is { Length: KeyIdLength } && TryDecodeCanonical(text, out var bytes) && bytes.Length == CoordinateLength;

    /// <summary>The RFC 7638 thumbprint: SHA-256 over the required members in lexical order.</summary>
    internal static string Thumbprint(string x, string y) =>
        Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $$"""{"crv":"{{Curve}}","kty":"{{KeyType}}","x":"{{x}}","y":"{{y}}"}""")));

    public static string Sign<TPayload>(ReadOnlySpan<byte> pkcs8PrivateKey, string keyId, string type, TPayload payload)
    {
        var header = JsonSerializer.SerializeToUtf8Bytes(new Header { Alg = Algorithm, Kid = keyId, Typ = type }, Wire);
        var signingInput = $"{Base64Url.EncodeToString(header)}.{Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(payload, Wire))}";

        using var ecdsa = ECDsa.Create();
        ecdsa.ImportPkcs8PrivateKey(pkcs8PrivateKey, out _);
        var signature = ecdsa.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256);
        return $"{signingInput}.{Base64Url.EncodeToString(signature)}";
    }

    /// <summary>
    /// Reads a compact JWS of type <paramref name="type"/> without verifying it. False for anything
    /// that is not three base64url parts with an ES256 header naming that type and a key by an id
    /// in the shape of one (<see cref="IsKeyId"/>): the id is stored and compared as a key id
    /// whether or not the signature is ever checked.
    /// </summary>
    public static bool TryRead<TPayload>(string? compact, string type, [NotNullWhen(true)] out Parsed<TPayload>? parsed)
        where TPayload : class
    {
        parsed = null;
        if (string.IsNullOrEmpty(compact) || compact.Length > MaxCompactLength)
            return false;

        var parts = compact.Split('.');
        if (parts.Length != 3)
            return false;

        try
        {
            var header = JsonSerializer.Deserialize<Header>(Base64Url.DecodeFromChars(parts[0]), ReadingClosed);
            if (header is not { Alg: Algorithm } || !IsKeyId(header.Kid) || header.Typ != type)
                return false;

            var payload = JsonSerializer.Deserialize<TPayload>(Base64Url.DecodeFromChars(parts[1]), Reading);
            if (payload is null || !TryDecodeCanonical(parts[2], out var signature) || signature.Length != SignatureLength)
                return false;

            parsed = new Parsed<TPayload>(
                header.Kid, payload, Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), signature);
            return true;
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

    public static bool Verify<TPayload>(PeerJwk key, Parsed<TPayload> parsed)
    {
        if (key.Kid != parsed.KeyId || !TryImport(key, out var ecdsa))
            return false;

        using (ecdsa)
            return ecdsa.VerifyData(parsed.SigningInput, parsed.Signature, HashAlgorithmName.SHA256);
    }

    private static bool TryImport(PeerJwk key, [NotNullWhen(true)] out ECDsa? ecdsa)
    {
        ecdsa = null;
        try
        {
            if (!TryDecodeCanonical(key.X, out var x) || x.Length != CoordinateLength
                || !TryDecodeCanonical(key.Y, out var y) || y.Length != CoordinateLength)
            {
                return false;
            }

            // Refuses a point that is not on the curve.
            ecdsa = ECDsa.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = x, Y = y },
            });
            return true;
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

    /// <summary>
    /// Decodes base64url that is written the one way its bytes encode to. The decoder alone also
    /// takes padding, white space and stray bits in the last character, which would let one value
    /// be written many ways.
    /// </summary>
    private static bool TryDecodeCanonical(string? text, [NotNullWhen(true)] out byte[]? bytes)
    {
        bytes = null;
        if (text is null)
            return false;

        try
        {
            var decoded = Base64Url.DecodeFromChars(text);
            if (Base64Url.EncodeToString(decoded) != text)
                return false;

            bytes = decoded;
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <param name="KeyId">The key the header says signed it.</param>
    /// <param name="Payload">The claims, which mean nothing until <see cref="Verify{TPayload}"/> passes.</param>
    /// <param name="SigningInput">The bytes the signature covers.</param>
    /// <param name="Signature">The signature as r and s, 32 bytes each.</param>
    public sealed record Parsed<TPayload>(string KeyId, TPayload Payload, byte[] SigningInput, byte[] Signature);

    private sealed record Header
    {
        [JsonPropertyName("alg")]
        public string Alg { get; init; } = string.Empty;

        [JsonPropertyName("kid")]
        public string Kid { get; init; } = string.Empty;

        [JsonPropertyName("typ")]
        public string Typ { get; init; } = string.Empty;
    }
}
