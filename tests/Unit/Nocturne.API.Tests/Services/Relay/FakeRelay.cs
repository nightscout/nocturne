using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Models.Relay;
using Nocturne.API.Services.Relay;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Relay;

/// <summary>
/// Nocturne Relay in process, as nocturne-cloud builds it (<c>services/relay</c>, #449): the
/// device-code connect, the entitlement endpoint and its signing keys, disconnect, and the socket.
/// Each rule here is the server's, not a reading of the protocol: polls closer than the interval
/// draw <c>slow_down</c>, disconnect checks the proof alone, the handshake checks the token, a
/// removed or rotated key is denied, the socket says hello, answers pings, closes an idle or flooding
/// socket and pushes a changed plan. It also checks every proof the way the relay does, failing the
/// test at the request that was wrong.
/// </summary>
internal sealed class FakeRelay : IHttpClientFactory, IAsyncDisposable
{
    public const string BaseUrl = "https://relay.test";
    public const string Issuer = BaseUrl;
    public const string VerificationUri = BaseUrl + "/connect";
    public const string UserCode = "WDJB-MJHT";

    /// <summary>The relay's device-code timings (<c>DeviceFlow</c>).</summary>
    public const int IntervalSeconds = 5;
    public const int SlowDownStepSeconds = 5;
    public static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(15);

    /// <summary>The relay's socket timings (<c>InstanceSocketSession</c>, <c>SocketTimings.Default</c>).</summary>
    public const int HeartbeatSeconds = 20;
    public static readonly TimeSpan Heartbeat = TimeSpan.FromSeconds(HeartbeatSeconds);
    public static readonly TimeSpan IdleCheckInterval = TimeSpan.FromSeconds(5);

    /// <summary>A decision on the next code polled: the account approves it.</summary>
    public const string Approve = "approve";

    /// <summary>A decision on the next code polled: it runs out before anyone approves it.</summary>
    public const string Expire = "expire";

    private readonly FakeTimeProvider _time;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, DeviceCode> _codes = [];
    private readonly HashSet<string> _denied = [];
    private readonly List<RelaySocketPeer> _openSockets = [];

    /// <summary>The signing keys the JWKS publishes, oldest first; the last signs new tokens. Each key's id is its thumbprint.</summary>
    private readonly List<ECDsa> _signingKeys = [ECDsa.Create(ECCurve.NamedCurves.nistP256)];

    private IHost? _socketHost;

    public FakeRelay(FakeTimeProvider time) => _time = time;

    /// <summary>Every request that reached the relay over HTTP.</summary>
    public ConcurrentQueue<RecordedRequest> Requests { get; } = new();

    /// <summary>The registered instances: id to key thumbprint.</summary>
    public Dictionary<string, string> Instances { get; } = [];

    /// <summary>What the entitlement endpoint, a connect and the socket say about each instance.</summary>
    public Dictionary<string, TokenShape> Plans { get; } = [];

    /// <summary>What an instance with no entry in <see cref="Plans"/> is told.</summary>
    public TokenShape DefaultPlan { get; set; } = new(RelayEntitlementState.Active);

    /// <summary>
    /// How many instances the one account behind every approval may hold (<c>DeviceFlow.ApproveAsync</c>,
    /// one per account). A new connect past it is not approved: the account is told so, and the code
    /// stays pending. A reconnect of an instance the account holds needs no room.
    /// </summary>
    public int InstanceLimit { get; set; } = 1;

    /// <summary>How many approvals the instance limit refused.</summary>
    public int RefusedForInstanceLimit { get; private set; }

    /// <summary>The account's decisions on the codes polled next, in turn. A code with none waits.</summary>
    public Queue<string> Decisions { get; } = new();

    /// <summary>
    /// The next HTTP answers, as a status and an error, ahead of everything else once each: a rate
    /// limit or an outage, which the relay can answer anywhere.
    /// </summary>
    public Queue<(HttpStatusCode Status, string Error, TimeSpan? RetryAfter)> Refusals { get; } = new();

    /// <summary>The next socket handshakes refused before the upgrade, once each: the relay's rate limit.</summary>
    public Queue<HttpStatusCode> HandshakeRefusals { get; } = new();

    /// <summary>When true, every request fails as if the relay could not be reached.</summary>
    public bool Unreachable { get; set; }

    /// <summary>When true, the handshake is accepted and never answered, as by a stuck load balancer.</summary>
    public bool HangHandshake { get; set; }

    /// <summary>When true, the JWKS answers 503.</summary>
    public bool KeySetUnavailable { get; set; }

    /// <summary>When set, JWKS requests wait for it.</summary>
    public TaskCompletionSource? KeySetGate { get; set; }

    /// <summary>
    /// When true, an approval comes without an instance id. The relay never sends that; it is for the
    /// instance's own check of the answer.
    /// </summary>
    public bool MalformedApproval { get; set; }

    /// <summary>
    /// When the relay last started, by its own clock. It refuses a proof dated before it
    /// (<c>ProofReplayCache.StartedAt</c>), which an instance whose clock is behind still sends.
    /// </summary>
    public DateTimeOffset StartedAt { get; private set; } = DateTimeOffset.MinValue;

    /// <summary>How long a socket may send nothing before the relay closes it with 4408; null turns that off.</summary>
    public TimeSpan? IdleTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Whether the relay answers each ping with a pong carrying <see cref="Transports"/>.</summary>
    public bool AnswerPings { get; set; } = true;

    /// <summary>
    /// When set, every frame the instance sends fails with <see cref="WebSocketException"/> while its
    /// receive still waits, as when the connection resets under a send.
    /// </summary>
    public bool FailSends { get; set; }

    /// <summary>When true, a frame the instance sends never goes out, and its send ignores its token.</summary>
    public bool HangSends { get; set; }

    /// <summary>The <c>discord</c> block of the hello, as JSON; the hello has none when null.</summary>
    public string? DiscordHello { get; set; }

    /// <summary>The frame the relay answers a frame other than a ping with; it answers nothing when this returns null.</summary>
    public Func<JsonObject, string?>? Answer { get; set; }

    /// <summary>The <c>transports</c> object of each pong.</summary>
    public string Transports { get; set; } = "{}";

    /// <summary>The sockets the instance opened, in order.</summary>
    public Channel<RelaySocketPeer> Sockets { get; } = Channel.CreateUnbounded<RelaySocketPeer>();

    public IReadOnlyList<RelaySocketPeer> OpenSockets
    {
        get
        {
            lock (_gate)
                return [.. _openSockets];
        }
    }

    internal FakeTimeProvider Time => _time;

    public sealed record RecordedRequest(string Method, string Path, IReadOnlyDictionary<string, string> Headers, string Body);

    private sealed class DeviceCode(string thumbprint, string? instanceId, DateTimeOffset expiresAt)
    {
        public string Thumbprint { get; } = thumbprint;
        public string? InstanceId { get; set; } = instanceId;
        public DateTimeOffset ExpiresAt { get; set; } = expiresAt;
        public string Status { get; set; } = "pending";
        public int Interval { get; set; } = IntervalSeconds;
        public DateTimeOffset? LastPolledAt { get; set; }
    }

    public sealed record TokenShape(
        RelayEntitlementState State,
        DateTimeOffset? PaidThrough = null,
        DateTimeOffset? GraceUntil = null);

    public HttpClient CreateClient(string name) => new(new Wire(this));

    /// <summary>The key id new tokens are signed under: the signing key's thumbprint, as the relay's.</summary>
    public string CurrentKeyId => KeyIdOf(_signingKeys[^1]);

    /// <summary>A token as the relay mints it, with any field overridable to make it wrong.</summary>
    public string Mint(
        string instanceId,
        string thumbprint,
        TokenShape? shape = null,
        DateTimeOffset? issuedAt = null,
        TimeSpan? lifetime = null,
        string? issuer = null,
        string? keyId = null,
        string type = RelayProtocol.EntitlementType,
        string? state = null,
        ECDsa? signWith = null)
    {
        var iat = issuedAt ?? _time.GetUtcNow();
        var plan = shape ?? new TokenShape(RelayEntitlementState.Active);
        var header = new JsonObject { ["alg"] = "ES256", ["typ"] = type, ["kid"] = keyId ?? CurrentKeyId };
        var claims = new JsonObject
        {
            ["iss"] = issuer ?? Issuer,
            ["sub"] = instanceId,
            ["cnf"] = new JsonObject { ["jkt"] = thumbprint },
            ["state"] = state ?? StateName(plan.State),
            ["paid_through"] = plan.PaidThrough?.ToUnixTimeSeconds(),
            ["grace_until"] = plan.GraceUntil?.ToUnixTimeSeconds(),
            ["features"] = new JsonArray("chat", "signin"),
            ["limits"] = new JsonObject { ["linked_people"] = 25 },
            ["iat"] = iat.ToUnixTimeSeconds(),
            ["exp"] = (iat + (lifetime ?? TimeSpan.FromHours(6))).ToUnixTimeSeconds(),
        };
        var input = $"{Encode(header)}.{Encode(claims)}";
        var signature = (signWith ?? _signingKeys[^1]).SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256);
        return $"{input}.{Base64Url.EncodeToString(signature)}";
    }

    /// <summary>An ID token as the sign-in broker signs it: <paramref name="claims"/> under the current key, typed <c>JWT</c>.</summary>
    public string MintIdToken(JsonObject claims, ECDsa? signWith = null)
    {
        var header = new JsonObject { ["alg"] = "ES256", ["typ"] = "JWT", ["kid"] = CurrentKeyId };
        var input = $"{Encode(header)}.{Encode(claims)}";
        var signature = (signWith ?? _signingKeys[^1]).SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256);
        return $"{input}.{Base64Url.EncodeToString(signature)}";
    }

    /// <summary>A link claim as the relay mints it (<c>LinkClaims.Mint</c>), with any field overridable to make it wrong.</summary>
    public string MintLinkClaim(
        string instanceId,
        string purpose = "link",
        string? sub = "123456789012345678",
        string? state = null,
        string? guildId = null,
        string? username = "dana",
        DateTimeOffset? issuedAt = null,
        TimeSpan? lifetime = null,
        string? issuer = null,
        string type = RelayProtocol.LinkClaimType)
    {
        var iat = issuedAt ?? _time.GetUtcNow();
        var header = new JsonObject { ["alg"] = "ES256", ["typ"] = type, ["kid"] = CurrentKeyId };
        var claims = new JsonObject { ["iss"] = issuer ?? Issuer, ["aud"] = instanceId, ["purpose"] = purpose };
        if (sub is not null)
            claims["sub"] = sub;
        if (username is not null)
            claims["username"] = username;
        if (guildId is not null)
            claims["guild_id"] = guildId;
        if (state is not null)
            claims["state"] = state;
        claims["iat"] = iat.ToUnixTimeSeconds();
        claims["exp"] = (iat + (lifetime ?? TimeSpan.FromMinutes(15))).ToUnixTimeSeconds();
        claims["jti"] = Guid.NewGuid().ToString("N");
        var input = $"{Encode(header)}.{Encode(claims)}";
        var signature = _signingKeys[^1].SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256);
        return $"{input}.{Base64Url.EncodeToString(signature)}";
    }

    public static string StateName(RelayEntitlementState state) => state switch
    {
        RelayEntitlementState.Active => "active",
        RelayEntitlementState.PastDue => "past_due",
        RelayEntitlementState.Grace => "grace",
        _ => "ended",
    };

    public TokenShape PlanOf(string instanceId) => Plans.TryGetValue(instanceId, out var plan) ? plan : DefaultPlan;

    public string MintFor(string instanceId) => Mint(instanceId, Instances[instanceId], PlanOf(instanceId));

    private static string Encode(JsonNode node) => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(node.ToJsonString()));

    public string KeySet() =>
        new JsonObject
        {
            ["keys"] = new JsonArray([.. _signingKeys.Select(k =>
            {
                var q = k.ExportParameters(false).Q;
                return (JsonNode)new JsonObject
                {
                    ["kty"] = "EC", ["crv"] = "P-256", ["kid"] = KeyIdOf(k), ["use"] = "sig", ["alg"] = "ES256",
                    ["x"] = Base64Url.EncodeToString(q.X), ["y"] = Base64Url.EncodeToString(q.Y),
                };
            })]),
        }.ToJsonString();

    /// <summary>Signs new tokens with a new key, publishing it beside the previous one, as the relay rotates. Returns its id.</summary>
    public string RotateSigningKey()
    {
        _signingKeys.Add(ECDsa.Create(ECCurve.NamedCurves.nistP256));
        if (_signingKeys.Count > 2)
        {
            _signingKeys[0].Dispose();
            _signingKeys.RemoveAt(0);
        }

        return CurrentKeyId;
    }

    /// <summary>A token signed by the key published before the current one.</summary>
    public string MintWithPreviousKey(string instanceId, string thumbprint) =>
        Mint(instanceId, thumbprint, keyId: KeyIdOf(_signingKeys[0]), signWith: _signingKeys[0]);

    private static string KeyIdOf(ECDsa key)
    {
        var q = key.ExportParameters(false).Q;
        return Thumbprint(Base64Url.EncodeToString(q.X), Base64Url.EncodeToString(q.Y));
    }

    public static string Thumbprint(string x, string y) =>
        Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes($$"""{"crv":"P-256","kty":"EC","x":"{{x}}","y":"{{y}}"}""")));

    /// <summary>Removes the instance as the dashboard does: denies its key and closes its socket with 4401.</summary>
    public async Task RemoveInstanceAsync(string instanceId)
    {
        var thumbprint = Instances[instanceId];
        Instances.Remove(instanceId);
        _denied.Add(thumbprint);
        if (SocketOf(instanceId) is { } socket)
            await socket.CloseAsync(RelayProtocol.CloseCodes.KeyRefused);
    }

    /// <summary>
    /// Restarts the relay: every socket closes with 1012, and proofs dated before
    /// <paramref name="clockAhead"/> past now are refused, as from an instance whose clock is that far behind.
    /// </summary>
    public async Task RestartAsync(TimeSpan clockAhead = default)
    {
        StartedAt = _time.GetUtcNow() + clockAhead;
        foreach (var socket in OpenSockets)
            await socket.CloseAsync(RelayProtocol.CloseCodes.Restarting);
    }

    /// <summary>Pushes the instance's plan down its socket, closing it with 4403 when the plan has ended (<c>EntitlementService.RefreshAsync</c>).</summary>
    public async Task PushPlanAsync(string instanceId)
    {
        var socket = SocketOf(instanceId) ?? throw new InvalidOperationException("The instance has no socket open.");
        await socket.SendAsync($$"""{"type":"entitlement","entitlement":"{{MintFor(instanceId)}}"}""");
        if (PlanOf(instanceId).State == RelayEntitlementState.Ended)
            await socket.CloseAsync(RelayProtocol.CloseCodes.EntitlementEnded);
    }

    /// <summary>Closes the instance's socket with 4409, as a second socket under its key does.</summary>
    public async Task ReplaceSocketAsync(string instanceId) =>
        await (SocketOf(instanceId) ?? throw new InvalidOperationException("The instance has no socket open."))
            .CloseAsync(RelayProtocol.CloseCodes.Replaced);

    private RelaySocketPeer? SocketOf(string instanceId)
    {
        lock (_gate)
            return _openSockets.LastOrDefault(s => s.InstanceId == instanceId && !s.Closed.Task.IsCompleted);
    }

    /// <summary>
    /// Checks a proof as the relay does and returns the thumbprint of the key that made it, or null
    /// for a proof dated before <see cref="StartedAt"/>, which the relay refuses with
    /// <c>invalid_proof</c>. Fails the test on anything else the relay refuses.
    /// </summary>
    public string? VerifyProof(string? proof, string method, Uri target, string? accessToken)
    {
        proof.Should().NotBeNullOrEmpty("every request to the relay carries a proof");
        var parts = proof!.Split('.');
        parts.Should().HaveCount(3);
        var header = JsonNode.Parse(Base64Url.DecodeFromChars(parts[0]))!.AsObject();
        var claims = JsonNode.Parse(Base64Url.DecodeFromChars(parts[1]))!.AsObject();
        header["typ"]!.GetValue<string>().Should().Be("dpop+jwt");
        header["alg"]!.GetValue<string>().Should().Be("ES256");
        var jwk = header["jwk"]!.AsObject();
        jwk.Select(p => p.Key).Should().BeEquivalentTo(["kty", "crv", "x", "y"], "a proof's jwk carries the public key only");

        using var key = ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint
            {
                X = Base64Url.DecodeFromChars(jwk["x"]!.GetValue<string>()),
                Y = Base64Url.DecodeFromChars(jwk["y"]!.GetValue<string>()),
            },
        });
        key.VerifyData(Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), Base64Url.DecodeFromChars(parts[2]), HashAlgorithmName.SHA256)
            .Should().BeTrue("the proof is signed by the key it names");

        claims["htm"]!.GetValue<string>().Should().Be(method);
        var https = new UriBuilder(target) { Scheme = target.Scheme == "wss" ? "https" : target.Scheme, Query = "", Port = -1 }.Uri;
        claims["htu"]!.GetValue<string>().Should().Be(https.GetLeftPart(UriPartial.Path));
        claims["jti"]!.GetValue<string>().Should().HaveLength(22);
        var iat = claims["iat"]!.GetValue<long>();
        Math.Abs(iat - _time.GetUtcNow().ToUnixTimeSeconds()).Should().BeLessThanOrEqualTo(60);

        if (accessToken is null)
            claims.ContainsKey("ath").Should().BeFalse();
        else
            claims["ath"]!.GetValue<string>().Should().Be(Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(accessToken))));

        if (DateTimeOffset.FromUnixTimeSeconds(iat) < StartedAt)
            return null;

        return Thumbprint(jwk["x"]!.GetValue<string>(), jwk["y"]!.GetValue<string>());
    }

    /// <summary>
    /// The token checks of a token-carrying request (<c>SignedRequests.Entitled</c>): signed by a
    /// published key, issued here, current and bound to the proof's key, then the deny list, then the
    /// state. Returns the refusal, or the instance and state the token names.
    /// </summary>
    private (HttpStatusCode? Status, string? Error, string InstanceId, string State) CheckEntitled(string? token, string thumbprint)
    {
        var invalid = ((HttpStatusCode?)HttpStatusCode.Unauthorized, (string?)RelayProtocol.Errors.InvalidToken, "", "");
        if (token?.Split('.') is not [var head, var body, var signature])
            return invalid;

        var header = JsonNode.Parse(Base64Url.DecodeFromChars(head))!.AsObject();
        var signer = _signingKeys.FirstOrDefault(k => KeyIdOf(k) == header["kid"]?.GetValue<string>());
        if (signer is null
            || header["typ"]?.GetValue<string>() != RelayProtocol.EntitlementType
            || !signer.VerifyData(Encoding.ASCII.GetBytes($"{head}.{body}"), Base64Url.DecodeFromChars(signature), HashAlgorithmName.SHA256))
        {
            return invalid;
        }

        var claims = JsonNode.Parse(Base64Url.DecodeFromChars(body))!.AsObject();
        if (claims["iss"]?.GetValue<string>() != Issuer
            || claims["exp"]!.GetValue<long>() <= _time.GetUtcNow().ToUnixTimeSeconds()
            || claims["cnf"]?["jkt"]?.GetValue<string>() != thumbprint)
        {
            return invalid;
        }

        var instanceId = claims["sub"]!.GetValue<string>();
        var state = claims["state"]!.GetValue<string>();
        if (_denied.Contains(thumbprint))
            return (HttpStatusCode.Unauthorized, RelayProtocol.Errors.UnknownKey, instanceId, state);
        if (state == "ended")
            return (HttpStatusCode.Forbidden, RelayProtocol.Errors.EntitlementEnded, instanceId, state);
        return (null, null, instanceId, state);
    }

    private async Task<HttpResponseMessage> AnswerAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync();
        var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value));
        var path = request.RequestUri!.AbsolutePath.TrimStart('/');
        Requests.Enqueue(new RecordedRequest(request.Method.Method, path, headers, body));

        if (Unreachable)
            throw new HttpRequestException("The relay cannot be reached.");

        if (path == RelayProtocol.JwksPath)
        {
            if (KeySetGate is { } gate)
                await gate.Task.WaitAsync(ct);
            return KeySetUnavailable ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : Json(HttpStatusCode.OK, KeySet());
        }

        var authorization = request.Headers.Authorization is { } auth ? $"{auth.Scheme} {auth.Parameter}" : null;
        var thumbprint = VerifyProof(
            request.Headers.TryGetValues("DPoP", out var proofs) ? proofs.Single() : null,
            request.Method.Method, request.RequestUri, authorization?["DPoP ".Length..]);

        if (Refusals.TryDequeue(out var refusal))
        {
            var refused = Error(refusal.Status, refusal.Error);
            if (refusal.RetryAfter is { } wait)
                refused.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(wait);
            return refused;
        }

        if (thumbprint is null)
            return Error(HttpStatusCode.Unauthorized, RelayProtocol.Errors.InvalidProof);

        return (request.Method.Method, path) switch
        {
            ("POST", RelayProtocol.DeviceAuthorizationPath) => StartConnect(body, thumbprint),
            ("POST", RelayProtocol.TokenPath) => await PollAsync(body, thumbprint),
            ("GET", RelayProtocol.EntitlementPath) => Instances.FirstOrDefault(i => i.Value == thumbprint).Key is { } instance
                ? Json(HttpStatusCode.OK, $$"""{"entitlement":"{{MintFor(instance)}}"}""")
                : Error(HttpStatusCode.Unauthorized, RelayProtocol.Errors.UnknownKey),
            ("DELETE", RelayProtocol.InstancePath) => await DisconnectAsync(thumbprint),
            ("POST", RelayProtocol.DiscordAuthorizePath) => AuthorizeDiscord(body, authorization?["DPoP ".Length..], thumbprint),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        };
    }

    /// <summary>The address the relay answers a Discord authorization with, without its query.</summary>
    public string DiscordAuthorizeAddress { get; set; } = "https://discord.com/oauth2/authorize";

    /// <summary><c>DiscordOAuthEndpoints.Authorize</c>: the entitlement, the purpose and a return address on the instance's origins.</summary>
    private HttpResponseMessage AuthorizeDiscord(string body, string? token, string thumbprint)
    {
        var (status, error, _, _) = CheckEntitled(token, thumbprint);
        if (status is { } refused)
            return Error(refused, error!);

        var json = JsonNode.Parse(body)!.AsObject();
        var purpose = json["purpose"]?.GetValue<string>();
        var returnTo = json["return_to"]?.GetValue<string>();
        var state = json["state"]?.GetValue<string>();
        if (purpose is not ("link" or "install") || state is not { Length: > 0 and <= 128 })
            return Error(HttpStatusCode.BadRequest, "invalid_request");
        if (!Uri.TryCreate(returnTo, UriKind.Absolute, out var uri) || uri.Scheme != "https")
            return Error(HttpStatusCode.BadRequest, RelayProtocol.Errors.InvalidReturnTo);

        return Json(HttpStatusCode.OK, $$"""{"url":"{{DiscordAuthorizeAddress}}?purpose={{purpose}}&state={{Uri.EscapeDataString(state)}}"}""");
    }

    /// <summary><c>InstanceEndpoints.StartDeviceAuthorization</c> and <c>DeviceFlow.StartAsync</c>.</summary>
    private HttpResponseMessage StartConnect(string body, string thumbprint)
    {
        var json = JsonNode.Parse(body)!.AsObject();
        var publicJwk = json["public_jwk"]!.AsObject();
        if (Thumbprint(publicJwk["x"]!.GetValue<string>(), publicJwk["y"]!.GetValue<string>()) != thumbprint)
            return Error(HttpStatusCode.BadRequest, "invalid_request");
        if (json["display_name"]?.GetValue<string>().Trim() is not { Length: > 0 and <= 100 })
            return Error(HttpStatusCode.BadRequest, "invalid_request");
        if (!OriginsAcceptable(json["origins"]))
            return Error(HttpStatusCode.BadRequest, "invalid_request");

        string? instanceId = null;
        if (json["instance_id"] is { } idNode)
        {
            if (!Guid.TryParse(idNode.GetValue<string>(), out _))
                return Error(HttpStatusCode.BadRequest, "invalid_request");
            instanceId = Instances.ContainsKey(idNode.GetValue<string>()) ? idNode.GetValue<string>() : null;
        }

        if (Instances.ContainsValue(thumbprint) || _denied.Contains(thumbprint))
            return Error(HttpStatusCode.BadRequest, "invalid_request");

        var code = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        _codes[code] = new DeviceCode(thumbprint, instanceId, _time.GetUtcNow() + CodeLifetime);
        return Json(HttpStatusCode.OK, $$"""
            {"device_code":"{{code}}","user_code":"{{UserCode}}","verification_uri":"{{VerificationUri}}",
             "verification_uri_complete":"{{VerificationUri}}?code={{UserCode}}","expires_in":{{(int)CodeLifetime.TotalSeconds}},"interval":{{IntervalSeconds}}}
            """);
    }

    /// <summary>
    /// <c>InstanceOrigins.Normalize</c>: one https apex and, unless it is an address, the wildcard
    /// over it and nothing else.
    /// </summary>
    private static bool OriginsAcceptable(JsonNode? node)
    {
        if (node is not JsonArray { Count: 1 or 2 } array)
            return false;

        var origins = array.Select(o => o?.GetValueKind() == JsonValueKind.String ? o.GetValue<string>() : "").ToList();
        var apexes = origins.Where(o => !o.Contains("://*.", StringComparison.Ordinal)).ToList();
        if (apexes is not [var text]
            || !Uri.TryCreate(text, UriKind.Absolute, out var apex)
            || apex.Scheme != "https"
            || apex.AbsolutePath != "/"
            || apex.Query.Length > 0)
        {
            return false;
        }

        var isAddress = apex.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6;
        if (!isAddress && !apex.Host.Contains('.') && apex.Host != "localhost")
            return false;

        var wildcards = origins.Where(o => o.Contains("://*.", StringComparison.Ordinal)).ToList();
        return wildcards.Count == 0 || !isAddress && wildcards[0] == $"https://*.{apex.Authority}";
    }

    /// <summary><c>DeviceFlow.PollAsync</c>, with the account's decision from <see cref="Decisions"/>.</summary>
    private async Task<HttpResponseMessage> PollAsync(string body, string thumbprint)
    {
        var json = JsonNode.Parse(body)!.AsObject();
        if (json["grant_type"]?.GetValue<string>() != RelayProtocol.DeviceCodeGrantType)
            return Error(HttpStatusCode.BadRequest, "unsupported_grant_type");
        if (!_codes.TryGetValue(json["device_code"]!.GetValue<string>(), out var code))
            return Error(HttpStatusCode.BadRequest, RelayProtocol.Errors.ExpiredToken);
        if (code.Thumbprint != thumbprint)
            return Error(HttpStatusCode.Unauthorized, RelayProtocol.Errors.InvalidProof);

        var now = _time.GetUtcNow();
        if (code.Status == "pending" && now < code.ExpiresAt && Decisions.TryDequeue(out var decision))
        {
            switch (decision)
            {
                case Approve:
                    if (code.InstanceId is { } id && !Instances.ContainsKey(id))
                        code.InstanceId = null;
                    if (code.InstanceId is null
                        && Instances.Count + _codes.Values.Count(c => c.Status == "approved" && c.InstanceId is null) >= InstanceLimit)
                    {
                        RefusedForInstanceLimit++;
                        break;
                    }

                    code.Status = "approved";
                    break;
                case RelayProtocol.Errors.AccessDenied:
                    code.Status = "denied";
                    break;
                case Expire:
                    code.ExpiresAt = now;
                    break;
            }
        }

        if (code.Status == "redeemed" || now >= code.ExpiresAt)
            return Error(HttpStatusCode.BadRequest, RelayProtocol.Errors.ExpiredToken);
        if (code.Status == "denied")
            return Error(HttpStatusCode.BadRequest, RelayProtocol.Errors.AccessDenied);

        if (code.Status == "pending")
        {
            var tooSoon = code.LastPolledAt is { } last && now - last < TimeSpan.FromSeconds(code.Interval);
            code.LastPolledAt = now;
            if (tooSoon)
                code.Interval += SlowDownStepSeconds;
            return Error(HttpStatusCode.BadRequest, tooSoon ? RelayProtocol.Errors.SlowDown : RelayProtocol.Errors.AuthorizationPending);
        }

        string instanceId;
        if (code.InstanceId is { } reconnected)
        {
            instanceId = reconnected;
            _denied.Add(Instances[instanceId]);
        }
        else
        {
            instanceId = Guid.NewGuid().ToString();
        }

        Instances[instanceId] = thumbprint;
        code.Status = "redeemed";
        if (code.InstanceId is not null && SocketOf(instanceId) is { } replaced)
            await replaced.CloseAsync(RelayProtocol.CloseCodes.Replaced);

        return Json(HttpStatusCode.OK, $$"""{"instance_id":"{{(MalformedApproval ? "" : instanceId)}}","entitlement":"{{MintFor(instanceId)}}"}""");
    }

    /// <summary><c>InstanceEndpoints.Disconnect</c>: the proof and the key alone; a token, if sent, is not read.</summary>
    private async Task<HttpResponseMessage> DisconnectAsync(string thumbprint)
    {
        if (Instances.FirstOrDefault(i => i.Value == thumbprint).Key is not { } instance)
            return Error(HttpStatusCode.Unauthorized, RelayProtocol.Errors.UnknownKey);

        await RemoveInstanceAsync(instance);
        return new HttpResponseMessage(HttpStatusCode.NoContent);
    }

    private static HttpResponseMessage Error(HttpStatusCode status, string error) => Json(status, $$"""{"error":"{{error}}"}""");

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class Wire(FakeRelay relay) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            relay.AnswerAsync(request, ct);
    }

    /// <summary>The socket's side of the relay, hosted in a TestServer the instance connects to.</summary>
    public IRelaySocketConnector SocketConnector => new Connector(this);

    private async Task<TestServer> SocketServerAsync()
    {
        if (_socketHost is not null)
            return _socketHost.GetTestServer();

        _socketHost = await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .Configure(app =>
                {
                    app.UseWebSockets();
                    app.Run(AcceptAsync);
                }))
            .StartAsync();
        return _socketHost.GetTestServer();
    }

    /// <summary>
    /// <c>InstanceEndpoints.OpenSocket</c> after the handshake passed: the socket replaces the
    /// instance's earlier one (4409), says hello, and is checked against what the relay holds now.
    /// </summary>
    private async Task AcceptAsync(HttpContext context)
    {
        var instanceId = context.Request.Headers["X-Test-Instance"].ToString();
        var thumbprint = context.Request.Headers["X-Test-Key"].ToString();
        var tokenState = context.Request.Headers["X-Test-State"].ToString();
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        var peer = new RelaySocketPeer(socket, instanceId, this);

        if (SocketOf(instanceId) is { } earlier)
            await earlier.CloseAsync(RelayProtocol.CloseCodes.Replaced);
        lock (_gate)
            _openSockets.Add(peer);

        var running = peer.RunAsync();
        var discord = DiscordHello is { } block ? $",\"discord\":{block}" : string.Empty;
        await peer.SendAsync($$"""{"type":"hello","instance_id":"{{instanceId}}","heartbeat_seconds":{{HeartbeatSeconds}}{{discord}}}""");

        if (Instances.GetValueOrDefault(instanceId) != thumbprint)
        {
            await peer.CloseAsync(RelayProtocol.CloseCodes.KeyRefused);
        }
        else if (StateName(PlanOf(instanceId).State) != tokenState)
        {
            await PushPlanAsync(instanceId);
        }

        await Sockets.Writer.WriteAsync(peer);
        await running;
    }

    private sealed class Connector(FakeRelay relay) : IRelaySocketConnector
    {
        public async Task<WebSocket> ConnectAsync(Uri uri, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        {
            if (relay.Unreachable)
                throw new HttpRequestException("The relay cannot be reached.");
            if (relay.HangHandshake)
                await Task.Delay(Timeout.Infinite, ct);

            uri.Scheme.Should().Be("wss");
            uri.AbsolutePath.Should().Be("/" + RelayProtocol.SocketPath);
            var token = headers["Authorization"]["DPoP ".Length..];
            var thumbprint = relay.VerifyProof(headers["DPoP"], "GET", uri, token);

            if (relay.HandshakeRefusals.TryDequeue(out var refusal))
                throw new RelayHandshakeRefusedException(refusal);
            if (thumbprint is null)
                throw new RelayHandshakeRefusedException(HttpStatusCode.Unauthorized);

            var (status, _, instanceId, state) = relay.CheckEntitled(token, thumbprint);
            if (status is { } refused)
                throw new RelayHandshakeRefusedException(refused);

            var server = await relay.SocketServerAsync();
            var client = server.CreateWebSocketClient();
            client.ConfigureRequest = request =>
            {
                request.Headers["X-Test-Instance"] = instanceId;
                request.Headers["X-Test-Key"] = thumbprint;
                request.Headers["X-Test-State"] = state;
            };
            return new SendFailingSocket(await client.ConnectAsync(new Uri("ws://localhost/" + RelayProtocol.SocketPath), ct), relay);
        }
    }

    /// <summary>The instance's end of a socket, whose sends fail while <see cref="FailSends"/> is set and hang while <see cref="HangSends"/> is.</summary>
    private sealed class SendFailingSocket(WebSocket inner, FakeRelay relay) : WebSocket
    {
        public override WebSocketCloseStatus? CloseStatus => inner.CloseStatus;
        public override string? CloseStatusDescription => inner.CloseStatusDescription;
        public override WebSocketState State => inner.State;
        public override string? SubProtocol => inner.SubProtocol;

        public override void Abort() => inner.Abort();

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
            inner.CloseAsync(closeStatus, statusDescription, cancellationToken);

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
            inner.CloseOutputAsync(closeStatus, statusDescription, cancellationToken);

        public override void Dispose() => inner.Dispose();

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) =>
            inner.ReceiveAsync(buffer, cancellationToken);

        public override ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken) =>
            inner.ReceiveAsync(buffer, cancellationToken);

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) =>
            SendAsync((ReadOnlyMemory<byte>)buffer, messageType, endOfMessage, cancellationToken).AsTask();

        public override ValueTask SendAsync(ReadOnlyMemory<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) =>
            relay.FailSends
                ? throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely)
                : relay.HangSends
                    ? new ValueTask(new TaskCompletionSource().Task)
                    : inner.SendAsync(buffer, messageType, endOfMessage, cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var socket in OpenSockets)
            socket.Abort();
        if (_socketHost is not null)
        {
            await _socketHost.StopAsync();
            _socketHost.Dispose();
        }

        foreach (var key in _signingKeys)
            key.Dispose();
    }
}

/// <summary>
/// One socket as the relay holds it (<c>InstanceSocketSession</c>): reads every frame the instance
/// sends, answers pings, closes it when it goes quiet (4408) or floods (1008), and lets a test read
/// those frames, send its own and close it with a code.
/// </summary>
internal sealed class RelaySocketPeer(WebSocket socket, string instanceId, FakeRelay relay)
{
    private readonly Channel<JsonObject> _frames = Channel.CreateUnbounded<JsonObject>();
    private readonly SemaphoreSlim _send = new(1, 1);
    private readonly CancellationTokenSource _done = new();
    private long _lastFrameTicks = relay.Time.GetUtcNow().UtcTicks;

    public string InstanceId { get; } = instanceId;

    /// <summary>Completes when the socket has ended.</summary>
    public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The code the instance closed the socket with, when it closed first.</summary>
    public WebSocketCloseStatus? ClosedByInstance { get; private set; }

    /// <summary>The code the relay closed the socket with, when it closed first.</summary>
    public int? ClosedByRelay { get; private set; }

    public async Task SendAsync(string json)
    {
        await _send.WaitAsync();
        try
        {
            if (socket.State == WebSocketState.Open)
                await socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None);
        }
        catch (Exception ex) when (InstanceIsGone(ex))
        {
        }
        finally
        {
            _send.Release();
        }
    }

    /// <summary>The next text frame the instance sent, as JSON.</summary>
    public async Task<JsonObject> ReceiveAsync(TimeSpan? timeout = null)
    {
        using var cts = new CancellationTokenSource(timeout ?? Eventually.DefaultPatience);
        return await _frames.Reader.ReadAsync(cts.Token);
    }

    /// <summary>Sends the relay's close frame; the socket ends when the instance answers it.</summary>
    public async Task CloseAsync(int code)
    {
        await _send.WaitAsync();
        try
        {
            if (socket.State == WebSocketState.Open)
            {
                ClosedByRelay ??= code;
                await socket.CloseOutputAsync((WebSocketCloseStatus)code, null, CancellationToken.None);
            }
            else if (socket.State == WebSocketState.CloseReceived)
            {
                await socket.CloseOutputAsync((WebSocketCloseStatus)code, null, CancellationToken.None);
            }
        }
        catch (Exception ex) when (InstanceIsGone(ex))
        {
        }
        finally
        {
            _send.Release();
        }
    }

    /// <summary>
    /// Whether a send or a receive failed because the instance dropped the socket. Until the relay's receive
    /// reports it the socket still reads as open, and the test host's socket then fails with an
    /// <see cref="IOException"/>, or with an <see cref="ObjectDisposedException"/> once the request that
    /// accepted it has ended.
    /// </summary>
    private static bool InstanceIsGone(Exception ex) => ex is WebSocketException or IOException or ObjectDisposedException;

    public void Abort()
    {
        socket.Abort();
        Closed.TrySetResult();
    }

    internal async Task RunAsync()
    {
        var idle = WatchIdleAsync(_done.Token);
        var flood = new RelayFloodLimit(relay.Time);
        var buffer = new byte[64 * 1024];
        try
        {
            while (true)
            {
                var length = 0;
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer, length, buffer.Length - length), _done.Token);
                    length += result.Count;
                }
                while (!result.EndOfMessage && result.MessageType != WebSocketMessageType.Close);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    if (ClosedByRelay is null)
                        ClosedByInstance = socket.CloseStatus;
                    if (socket.State == WebSocketState.CloseReceived)
                        await CloseAsync((int)WebSocketCloseStatus.NormalClosure);
                    break;
                }

                Interlocked.Exchange(ref _lastFrameTicks, relay.Time.GetUtcNow().UtcTicks);
                if (!flood.TryTake())
                {
                    await CloseAsync(RelayProtocol.CloseCodes.PolicyViolation);
                    continue;
                }

                var frame = JsonNode.Parse(buffer.AsSpan(0, length))!.AsObject();
                await _frames.Writer.WriteAsync(frame);
                if (frame["type"]?.GetValue<string>() == RelayProtocol.Frames.Ping)
                {
                    if (relay.AnswerPings)
                        await SendAsync($$"""{"type":"pong","id":"{{frame["id"]!.GetValue<string>()}}","transports":{{relay.Transports}}}""");
                }
                else if (relay.Answer?.Invoke(frame) is { } answer)
                {
                    await SendAsync(answer);
                }
            }
        }
        catch (Exception ex) when (InstanceIsGone(ex) || ex is OperationCanceledException)
        {
        }
        finally
        {
            await _done.CancelAsync();
            await idle;
            Closed.TrySetResult();
        }
    }

    private async Task WatchIdleAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(FakeRelay.IdleCheckInterval, relay.Time, ct);
                if (relay.IdleTimeout is { } idle
                    && relay.Time.GetUtcNow().UtcTicks - Interlocked.Read(ref _lastFrameTicks) >= idle.Ticks)
                {
                    await CloseAsync(RelayProtocol.CloseCodes.Idle);
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
