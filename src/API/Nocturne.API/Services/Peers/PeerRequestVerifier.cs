using Nocturne.API.Models.Peers;
using Nocturne.Core.Contracts.Multitenancy;

namespace Nocturne.API.Services.Peers;

/// <param name="Token">The value of <see cref="PeerProtocol.RequestHeader"/>, or null when it was not sent.</param>
/// <param name="Method">The HTTP method as received; it matches the signed one in any case.</param>
/// <param name="Path">The path as the server decoded it, <c>PathBase</c> and <c>Path</c> together.</param>
/// <param name="Query">The query as received, with its question mark, or null for none.</param>
/// <param name="Body">The bytes of the body as received; empty for none.</param>
/// <param name="ContentType">The <c>Content-Type</c> header as received, or null for none.</param>
public sealed record PeerInboundRequest(
    string? Token, string Method, string Path, string? Query, ReadOnlyMemory<byte> Body, string? ContentType = null);

/// <summary>Why a request that claims to come from a peer is refused.</summary>
public enum PeerRequestRefusal
{
    /// <summary>This server has no address, so nothing can be addressed to it.</summary>
    Unavailable,

    /// <summary>
    /// It arrived on a site's host. Requests between servers are served at this server's address
    /// only; see <see cref="PeerRequestVerifier"/>.
    /// </summary>
    NotAtApex,

    /// <summary>
    /// No signature, one that is not a request signature, one that names its key by what is not a
    /// key id (<see cref="PeerJws.IsKeyId"/>), or a path that still holds a percent sign after
    /// decoding (<see cref="PeerRequestTarget"/>).
    /// </summary>
    Malformed,

    /// <summary>It carries a claim this release does not know; see <see cref="PeerRequestClaims"/>.</summary>
    UnknownClaim,

    UnsupportedVersion,

    /// <summary>Signed for another server.</summary>
    WrongAudience,

    NotYetValid,

    Expired,

    /// <summary>Signed to last longer than <see cref="PeerProtocol.MaxRequestLifetime"/>.</summary>
    LifetimeTooLong,

    /// <summary>
    /// A peer signed it, and this server does not deal with that peer now;
    /// <see cref="PeerRequestVerification.PeerRefusal"/> says why.
    /// </summary>
    PeerRefused,

    /// <summary>
    /// Signed by a key that is not pinned and in use for the server it names, which is also the
    /// answer when that server is no peer at all.
    /// </summary>
    UnknownKey,

    BadSignature,

    /// <summary>The method, path, content type or body is not the one that was signed.</summary>
    RequestMismatch,

    BodyTooLarge,

    /// <summary>Already used once.</summary>
    Replayed,
}

/// <summary>The peer that sent a request, or why the request is refused.</summary>
/// <remarks>
/// A refusal is for this server to act on and to log, not for the sender to read. The first
/// endpoint that answers a sender from one must answer <see cref="PeerRequestRefusal.UnknownKey"/>
/// and <see cref="PeerRequestRefusal.BadSignature"/> in exactly the same way: told apart, they tell
/// anyone who can send a request whether a key id is pinned here for an address.
/// </remarks>
/// <param name="Peer">The peer that sent the request, or null when the request is refused.</param>
/// <param name="Refusal">Why the request is refused, or null when it is accepted.</param>
/// <param name="PeerRefusal">Set with <see cref="PeerRequestRefusal.PeerRefused"/>.</param>
/// <param name="Site">
/// The id of the site on this server the peer signed the request for, or null when it named none.
/// The caller acts on this site and on no other, whatever host the request arrived on, and still
/// has to find that the site exists and is linked to this peer. It must answer "no such site" and
/// "not linked to you" in exactly the same way, or a linked peer could find out which sites exist.
/// </param>
/// <param name="ActingAccount">The peer's id of the account the request acts as, or null when it named none.</param>
public sealed record PeerRequestVerification(
    Peer? Peer,
    PeerRequestRefusal? Refusal,
    PeerRefusal? PeerRefusal = null,
    Guid? Site = null,
    Guid? ActingAccount = null)
{
    public static PeerRequestVerification Refused(PeerRequestRefusal refusal) => new(null, refusal);
}

/// <summary>
/// Verifies a request another server signed with <see cref="PeerRequestSigner"/>: that a peer this
/// server deals with sent it, to this server, just now, unchanged, and for the first time.
/// </summary>
/// <remarks>
/// Requests between servers are served at this server's address, on a path
/// <c>TenantResolutionMiddleware</c> admits with no tenant and does not serve as the sole tenant.
/// One that arrives where a tenant was resolved from the host is refused: the host is not signed,
/// so the site a request acts on is the one its signature names
/// (<see cref="PeerRequestVerification.Site"/>) and never the one its host points at.
/// <para>
/// The token is judged before the body is read, so a sender that is not a peer costs this server no
/// buffering. That holds only if nothing read the body first: run the check in middleware or a
/// resource filter, ahead of model binding, since the server's own body limit is far above
/// <see cref="MaxBodyBytes"/>. A refusal changes nothing about the peer; why is on
/// <see cref="PeerDirectory"/>.
/// </para>
/// </remarks>
public class PeerRequestVerifier(
    PeerIdentity identity,
    PeerDirectory directory,
    PeerRequestNonces nonces,
    ITenantAccessor tenant,
    TimeProvider time)
{
    public const int MaxBodyBytes = 1024 * 1024;

    private const int MaxRequestIdLength = 64;

    /// <summary>The year 9999, past which <see cref="DateTimeOffset"/> cannot represent a time.</summary>
    private const long MaxUnixSeconds = 253_402_300_799;

    /// <summary>
    /// Verifies <paramref name="request"/> and leaves its body readable from the start.
    /// </summary>
    public async Task<PeerRequestVerification> VerifyAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.Headers[PeerProtocol.RequestHeader] is not { Count: 1 } header)
            return PeerRequestVerification.Refused(PeerRequestRefusal.Malformed);

        var path = request.PathBase.Value + request.Path.Value;
        var (sender, refusal) = await AuthenticateAsync(header[0], path, ct);
        if (sender is null)
            return refusal!;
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

        return await AcceptAsync(
            sender,
            request.Method,
            PeerRequestTarget.Canonical(path, request.QueryString.Value),
            request.ContentType,
            body.GetBuffer().AsMemory(0, (int)body.Length),
            ct);
    }

    public async Task<PeerRequestVerification> VerifyAsync(PeerInboundRequest request, CancellationToken ct)
    {
        var (sender, refusal) = await AuthenticateAsync(request.Token, request.Path, ct);
        return sender is null
            ? refusal!
            : await AcceptAsync(
                sender,
                request.Method,
                PeerRequestTarget.Canonical(request.Path, request.Query),
                request.ContentType,
                request.Body,
                ct);
    }

    /// <summary>
    /// Everything that can be judged without the body: where it arrived, who signed it, for whom,
    /// and when. What costs nothing comes first, then one query for the key the token names, and
    /// the rest only for a token that key did sign.
    /// </summary>
    private async Task<(Sender? Sender, PeerRequestVerification? Refusal)> AuthenticateAsync(
        string? compact, string path, CancellationToken ct)
    {
        if (identity.Address is not { } address)
            return Refuse(PeerRequestRefusal.Unavailable);
        if (tenant.IsResolved)
            return Refuse(PeerRequestRefusal.NotAtApex);
        if (!PeerRequestTarget.IsDecoded(path))
            return Refuse(PeerRequestRefusal.Malformed);

        if (!PeerJws.TryRead<PeerRequestClaims>(compact, PeerProtocol.RequestTokenType, out var token)
            || !IsWellFormed(token.Payload))
        {
            return Refuse(PeerRequestRefusal.Malformed);
        }

        var claims = token.Payload;
        if (claims.Unknown is { Count: > 0 })
            return Refuse(PeerRequestRefusal.UnknownClaim);
        if (!PeerProtocol.SupportedVersions.Contains(claims.Ver))
            return Refuse(PeerRequestRefusal.UnsupportedVersion);
        if (claims.Aud != address)
            return Refuse(PeerRequestRefusal.WrongAudience);

        var now = time.GetUtcNow();
        var issued = DateTimeOffset.FromUnixTimeSeconds(claims.Iat);
        var expires = DateTimeOffset.FromUnixTimeSeconds(claims.Exp);
        if (expires - issued > PeerProtocol.MaxRequestLifetime)
            return Refuse(PeerRequestRefusal.LifetimeTooLong);
        if (now < issued - PeerProtocol.ClockSkew)
            return Refuse(PeerRequestRefusal.NotYetValid);
        if (now > expires + PeerProtocol.ClockSkew)
            return Refuse(PeerRequestRefusal.Expired);

        if (await directory.FindKeyInUseAsync(claims.Iss, token.KeyId, ct) is not { } key)
            return Refuse(PeerRequestRefusal.UnknownKey);
        if (!PeerJws.Verify(key, token))
            return Refuse(PeerRequestRefusal.BadSignature);

        var lookup = await directory.FindAsync(claims.Iss, ct);
        if (lookup.Peer is not { } peer)
            return (null, new PeerRequestVerification(null, PeerRequestRefusal.PeerRefused, lookup.Refusal));
        if (peer.Keys.All(k => k.Kid != token.KeyId))
            return Refuse(PeerRequestRefusal.UnknownKey);

        return (new Sender(peer, claims, (expires + PeerProtocol.ClockSkew).UtcDateTime), null);
    }

    /// <summary>That the request is the one <paramref name="sender"/> signed, and its first use.</summary>
    private async Task<PeerRequestVerification> AcceptAsync(
        Sender sender, string method, string target, string? contentType, ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        var claims = sender.Claims;
        if (!string.Equals(claims.Method, method, StringComparison.OrdinalIgnoreCase)
            || claims.Path != target
            || claims.ContentType != (string.IsNullOrEmpty(contentType) ? null : contentType)
            || claims.BodySha256 != PeerRequestClaims.Hash(body.Span))
        {
            return PeerRequestVerification.Refused(PeerRequestRefusal.RequestMismatch);
        }

        return await nonces.TryConsumeAsync(sender.Peer.Id, claims.Jti, sender.KeptUntil, ct)
            ? new PeerRequestVerification(
                sender.Peer,
                null,
                Site: claims.Site is null ? null : Guid.Parse(claims.Site),
                ActingAccount: claims.Act is null ? null : Guid.Parse(claims.Act))
            : PeerRequestVerification.Refused(PeerRequestRefusal.Replayed);
    }

    private static (Sender?, PeerRequestVerification?) Refuse(PeerRequestRefusal refusal) =>
        (null, PeerRequestVerification.Refused(refusal));

    private static bool IsWellFormed(PeerRequestClaims claims) =>
        claims is { Iss.Length: > 0, Aud.Length: > 0, Method.Length: > 0, BodySha256.Length: > 0 }
        && claims.Jti is { Length: > 0 and <= MaxRequestIdLength }
        && claims.Path is { Length: > 0 } path && path[0] == '/'
        && claims.ContentType is not ""
        && (claims.Site is null || PeerRequestClaims.IsId(claims.Site))
        && (claims.Act is null || PeerRequestClaims.IsId(claims.Act))
        && claims.Iat is > 0 and < MaxUnixSeconds
        && claims.Exp is > 0 and < MaxUnixSeconds
        && claims.Exp > claims.Iat;

    /// <summary>
    /// The peer whose key signed a request, and what it claims. <paramref name="KeptUntil"/> is when the request stops being
    /// accepted, which is how long its id is remembered.
    /// </summary>
    private sealed record Sender(Peer Peer, PeerRequestClaims Claims, DateTime KeptUntil);
}
