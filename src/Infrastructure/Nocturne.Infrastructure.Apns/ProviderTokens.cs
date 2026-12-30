using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Nocturne.Infrastructure.Apns;

/// <summary>A key, by what tells it apart. The digest is there because a caller can give another key under a known id.</summary>
internal readonly record struct KeyIdentity(string TeamId, string KeyId, string Digest)
{
    public static KeyIdentity Of(ApnsKey key) =>
        new(key.TeamId, key.KeyId, Convert.ToHexString(SHA256.HashData(key.PrivateKey.Span)));
}

/// <summary>
/// The signed tokens that authenticate each team, one for each key.
/// </summary>
/// <remarks>
/// Apple refuses a token that is older than an hour, and one that replaces another within twenty minutes. So one
/// token serves every send of <see cref="Lifetime"/>, also sends at the same moment: a signature is different each
/// time, and two of them are two tokens to Apple.
/// </remarks>
internal sealed class ProviderTokens(TimeProvider time, int limit)
{
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(50);

    /// <summary>The age below which a token that Apple refused is kept, since Apple would refuse a newer one too.</summary>
    internal static readonly TimeSpan RenewalFloor = TimeSpan.FromMinutes(20);

    private readonly Lock _gate = new();
    private readonly Dictionary<KeyIdentity, ProviderToken> _tokens = [];

    internal sealed record ProviderToken(string Jwt, DateTimeOffset IssuedAt, long Stamp)
    {
        public override string ToString() => nameof(ProviderToken);
    }

    /// <summary>The token of a key, or null when the private key cannot be read.</summary>
    public ProviderToken? For(KeyIdentity identity, ApnsKey key)
    {
        lock (_gate)
        {
            if (_tokens.TryGetValue(identity, out var kept) && Age(kept) < Lifetime)
                return kept;

            if (Sign(key) is not { } made)
                return null;

            if (_tokens.Count >= limit && !_tokens.ContainsKey(identity))
                MakeRoom();
            return _tokens[identity] = made;
        }
    }

    /// <summary>Apple did not take <paramref name="token"/>. The next send signs a new one when it is old enough.</summary>
    public void Refused(KeyIdentity identity, ProviderToken token)
    {
        lock (_gate)
        {
            if (_tokens.GetValueOrDefault(identity) == token && Age(token) >= RenewalFloor)
                _tokens.Remove(identity);
        }
    }

    /// <summary>
    /// The clock can be set back, which leaves the elapsed time right, and the machine can sleep, which leaves the
    /// clock right.
    /// </summary>
    private TimeSpan Age(ProviderToken token)
    {
        var elapsed = time.GetElapsedTime(token.Stamp);
        var byClock = time.GetUtcNow() - token.IssuedAt;
        return elapsed > byClock ? elapsed : byClock;
    }

    private void MakeRoom()
    {
        foreach (var (identity, token) in _tokens)
        {
            if (Age(token) >= Lifetime)
                _tokens.Remove(identity);
        }

        if (_tokens.Count >= limit)
            _tokens.Remove(_tokens.MinBy(entry => entry.Value.Stamp).Key);
    }

    private ProviderToken? Sign(ApnsKey key)
    {
        using var signer = Read(key.PrivateKey.Span);
        if (signer is null)
            return null;

        var now = time.GetUtcNow();
        var signed = $"{Segment(new { alg = "ES256", kid = key.KeyId })}.{Segment(new { iss = key.TeamId, iat = now.ToUnixTimeSeconds() })}";
        var signature = signer.SignData(Encoding.ASCII.GetBytes(signed), HashAlgorithmName.SHA256);
        return new ProviderToken($"{signed}.{Base64Url.EncodeToString(signature)}", now, time.GetTimestamp());

        static string Segment(object value) => Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(value));
    }

    public static bool CanRead(ReadOnlySpan<byte> privateKey)
    {
        using var key = Read(privateKey);
        return key is not null;
    }

    private static ECDsa? Read(ReadOnlySpan<byte> privateKey)
    {
        var key = ECDsa.Create();
        try
        {
            if (privateKey.IndexOf("-----BEGIN"u8) >= 0)
                key.ImportFromPem(Encoding.ASCII.GetString(privateKey));
            else
                key.ImportPkcs8PrivateKey(privateKey, out _);

            // ES256 signs on this curve only. A PEM can also hold a public key, which signs nothing.
            if (key.ExportParameters(includePrivateParameters: true) is { D: not null, Curve.Oid: { } curve }
                && curve.Value == ECCurve.NamedCurves.nistP256.Oid.Value)
            {
                return key;
            }
        }
        catch (Exception e) when (e is CryptographicException or ArgumentException or PlatformNotSupportedException)
        {
            // Not a key: the caller says so, in words that have nothing of it.
        }

        key.Dispose();
        return null;
    }
}
