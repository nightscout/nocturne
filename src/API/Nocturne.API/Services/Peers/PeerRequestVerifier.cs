using Microsoft.AspNetCore.Http.Extensions;
using Nocturne.API.Models.Peers;

namespace Nocturne.API.Services.Peers;

/// <param name="Token">The value of <see cref="PeerProtocol.RequestHeader"/>, or null when it was not sent.</param>
/// <param name="PathAndQuery">The path and query as received, percent-encoded.</param>
public sealed record PeerInboundRequest(string? Token, string Method, string PathAndQuery, ReadOnlyMemory<byte> Body);

/// <summary>Why a request that claims to come from a peer is refused.</summary>
public enum PeerRequestRefusal
{
    /// <summary>This server has no address, so nothing can be addressed to it.</summary>
    Unavailable,

    /// <summary>No signature, or one that is not a request signature.</summary>
    Malformed,

    UnsupportedVersion,

    /// <summary>Signed for another server.</summary>
    WrongAudience,

    NotYetValid,

    Expired,

    /// <summary>Signed to last longer than <see cref="PeerProtocol.MaxRequestLifetime"/>.</summary>
    LifetimeTooLong,

    /// <summary>The sender is not a peer this server deals with; <see cref="PeerRequestVerification.PeerRefusal"/> says why.</summary>
    PeerRefused,

    /// <summary>Signed by a key that is not pinned for the peer.</summary>
    UnknownKey,

    BadSignature,

    /// <summary>The method, path or body is not the one that was signed.</summary>
    RequestMismatch,

    BodyTooLarge,

    /// <summary>Already used once.</summary>
    Replayed,
}

/// <summary>The peer that sent a request, or why the request is refused.</summary>
/// <param name="PeerRefusal">Set with <see cref="PeerRequestRefusal.PeerRefused"/>.</param>
public sealed record PeerRequestVerification(Peer? Peer, PeerRequestRefusal? Refusal, PeerRefusal? PeerRefusal = null)
{
    public static PeerRequestVerification Refused(PeerRequestRefusal refusal) => new(null, refusal);
}

/// <summary>
/// Verifies a request another server signed with <see cref="PeerRequestSigner"/>: that a peer this
/// server deals with sent it, to this server, just now, unchanged, and for the first time.
/// </summary>
/// <remarks>
/// A refusal changes nothing about the peer; why is on <see cref="PeerDirectory"/>.
/// </remarks>
public class PeerRequestVerifier(
    PeerIdentity identity, PeerDirectory directory, PeerRequestNonces nonces, TimeProvider time)
{
    public const int MaxBodyBytes = 1024 * 1024;

    private const int MaxRequestIdLength = 64;

    /// <summary>
    /// Verifies <paramref name="request"/> and leaves its body readable from the start.
    /// </summary>
    public async Task<PeerRequestVerification> VerifyAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.Headers[PeerProtocol.RequestHeader] is not { Count: 1 } header)
            return PeerRequestVerification.Refused(PeerRequestRefusal.Malformed);
        if (request.ContentLength > MaxBodyBytes)
            return PeerRequestVerification.Refused(PeerRequestRefusal.BodyTooLarge);

        request.EnableBuffering();
        using var body = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, ct)) > 0)
        {
            body.Write(chunk, 0, read);
            if (body.Length > MaxBodyBytes)
                return PeerRequestVerification.Refused(PeerRequestRefusal.BodyTooLarge);
        }

        request.Body.Position = 0;

        return await VerifyAsync(
            new PeerInboundRequest(header[0], request.Method, request.GetEncodedPathAndQuery(), body.ToArray()), ct);
    }

    public async Task<PeerRequestVerification> VerifyAsync(PeerInboundRequest request, CancellationToken ct)
    {
        if (identity.Address is not { } address)
            return PeerRequestVerification.Refused(PeerRequestRefusal.Unavailable);

        if (!PeerJws.TryRead<PeerRequestClaims>(request.Token, PeerProtocol.RequestTokenType, out var token)
            || !IsWellFormed(token.Payload))
        {
            return PeerRequestVerification.Refused(PeerRequestRefusal.Malformed);
        }

        var claims = token.Payload;
        if (!PeerProtocol.SupportedVersions.Contains(claims.Ver))
            return PeerRequestVerification.Refused(PeerRequestRefusal.UnsupportedVersion);
        if (claims.Aud != address)
            return PeerRequestVerification.Refused(PeerRequestRefusal.WrongAudience);

        var now = time.GetUtcNow();
        var issued = DateTimeOffset.FromUnixTimeSeconds(claims.Iat);
        var expires = DateTimeOffset.FromUnixTimeSeconds(claims.Exp);
        if (expires - issued > PeerProtocol.MaxRequestLifetime)
            return PeerRequestVerification.Refused(PeerRequestRefusal.LifetimeTooLong);
        if (now < issued - PeerProtocol.ClockSkew)
            return PeerRequestVerification.Refused(PeerRequestRefusal.NotYetValid);
        if (now > expires + PeerProtocol.ClockSkew)
            return PeerRequestVerification.Refused(PeerRequestRefusal.Expired);

        var lookup = await directory.FindAsync(claims.Iss, ct);
        if (lookup.Peer is not { } peer)
            return new PeerRequestVerification(null, PeerRequestRefusal.PeerRefused, lookup.Refusal);

        if (peer.Keys.FirstOrDefault(k => k.Kid == token.KeyId) is not { } key)
            return PeerRequestVerification.Refused(PeerRequestRefusal.UnknownKey);
        if (!PeerJws.Verify(key, token))
            return PeerRequestVerification.Refused(PeerRequestRefusal.BadSignature);

        if (!string.Equals(claims.Method, request.Method, StringComparison.OrdinalIgnoreCase)
            || claims.Path != request.PathAndQuery
            || claims.BodySha256 != PeerRequestClaims.Hash(request.Body.Span))
        {
            return PeerRequestVerification.Refused(PeerRequestRefusal.RequestMismatch);
        }

        var kept = (expires + PeerProtocol.ClockSkew).UtcDateTime;
        return await nonces.TryConsumeAsync(peer.Id, claims.Jti, kept, ct)
            ? new PeerRequestVerification(peer, null)
            : PeerRequestVerification.Refused(PeerRequestRefusal.Replayed);
    }

    private static bool IsWellFormed(PeerRequestClaims claims) =>
        claims is { Iss.Length: > 0, Aud.Length: > 0, Method.Length: > 0, BodySha256.Length: > 0 }
        && claims.Jti is { Length: > 0 and <= MaxRequestIdLength }
        && claims.Path is { Length: > 0 } path && path[0] == '/'
        && claims.Iat is > 0 and < MaxUnixSeconds
        && claims.Exp is > 0 and < MaxUnixSeconds
        && claims.Exp > claims.Iat;

    /// <summary>The year 9999, past which <see cref="DateTimeOffset"/> cannot represent a time.</summary>
    private const long MaxUnixSeconds = 253_402_300_799;
}
