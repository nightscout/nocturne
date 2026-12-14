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

namespace Nocturne.API.Tests.Services.Relay;

/// <summary>
/// Nocturne Relay as the wire protocol (v1.1) describes it, in process: the device-code connect,
/// the entitlement endpoint and its signing keys, disconnect, and the socket. It checks every proof
/// the way the relay does, so a test that passes here sends what the real relay accepts.
/// </summary>
internal sealed class FakeRelay : IHttpClientFactory, IAsyncDisposable
{
    public const string BaseUrl = "https://relay.test";
    public const string Issuer = BaseUrl;
    public const string SigningKeyId = "relay-2026-12";

    /// <summary>The signing keys the JWKS publishes, oldest first; the last one signs new tokens.</summary>
    private readonly List<(string KeyId, ECDsa Key)> _signingKeys = [(SigningKeyId, ECDsa.Create(ECCurve.NamedCurves.nistP256))];

    private ECDsa Signing => _signingKeys[^1].Key;

    /// <summary>The key id new tokens are signed under.</summary>
    public string CurrentKeyId => _signingKeys[^1].KeyId;
    private readonly FakeTimeProvider _time;
    private readonly Dictionary<string, PendingCode> _codes = [];
    private int _nextCode;
    private int _nextInstance;
    private IHost? _socketHost;

    public FakeRelay(FakeTimeProvider time) => _time = time;

    /// <summary>Every request that reached the relay over HTTP.</summary>
    public ConcurrentQueue<RecordedRequest> Requests { get; } = new();

    /// <summary>The registered instances: id to key thumbprint.</summary>
    public Dictionary<string, string> Instances { get; } = [];

    /// <summary>What the entitlement endpoint and a connect's token say about each instance.</summary>
    public Dictionary<string, TokenShape> Plans { get; } = [];

    /// <summary>When true, every HTTP request fails as if the relay could not be reached.</summary>
    public bool Unreachable { get; set; }

    /// <summary>Answers to the token endpoint, in turn; an empty queue answers authorization_pending.</summary>
    public Queue<string> TokenAnswers { get; } = new();

    /// <summary>The next answer for any endpoint, as a status and an error, overriding everything else once.</summary>
    public Queue<(HttpStatusCode Status, string Error, TimeSpan? RetryAfter)> Refusals { get; } = new();

    /// <summary>The sockets the instance opened, in order.</summary>
    public Channel<RelaySocketPeer> Sockets { get; } = Channel.CreateUnbounded<RelaySocketPeer>();

    /// <summary>The status the socket handshake answers instead of opening, <see cref="HandshakeRefusalTimes"/> times.</summary>
    public HttpStatusCode? HandshakeRefusal { get; set; }

    /// <summary>How many handshakes in a row <see cref="HandshakeRefusal"/> refuses.</summary>
    public int HandshakeRefusalTimes { get; set; } = 1;

    public const string Approve = "approve";

    public sealed record RecordedRequest(string Method, string Path, IReadOnlyDictionary<string, string> Headers, string Body);

    private sealed record PendingCode(string Thumbprint, string? InstanceId);

    public sealed record TokenShape(
        RelayEntitlementState State,
        DateTimeOffset? PaidThrough = null,
        DateTimeOffset? GraceUntil = null);

    public HttpClient CreateClient(string name) => new(new Wire(this)) { BaseAddress = null };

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
        var signature = (signWith ?? Signing).SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256);
        return $"{input}.{Base64Url.EncodeToString(signature)}";
    }

    public static string StateName(RelayEntitlementState state) => state switch
    {
        RelayEntitlementState.Active => "active",
        RelayEntitlementState.PastDue => "past_due",
        RelayEntitlementState.Grace => "grace",
        _ => "ended",
    };

    /// <summary>What an instance with no entry in <see cref="Plans"/> is told.</summary>
    public TokenShape DefaultPlan { get; set; } = new(RelayEntitlementState.Active);

    public string MintFor(string instanceId) =>
        Mint(instanceId, Instances[instanceId], Plans.TryGetValue(instanceId, out var plan) ? plan : DefaultPlan);

    private static string Encode(JsonNode node) => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(node.ToJsonString()));

    public string KeySet() =>
        new JsonObject
        {
            ["keys"] = new JsonArray([.. _signingKeys.Select(k =>
            {
                var q = k.Key.ExportParameters(false).Q;
                return (JsonNode)new JsonObject
                {
                    ["kty"] = "EC", ["crv"] = "P-256", ["kid"] = k.KeyId, ["use"] = "sig", ["alg"] = "ES256",
                    ["x"] = Base64Url.EncodeToString(q.X), ["y"] = Base64Url.EncodeToString(q.Y),
                };
            })]),
        }.ToJsonString();

    /// <summary>Signs new tokens with a new key, publishing it beside the previous one, as the relay rotates.</summary>
    public void RotateSigningKey(string keyId)
    {
        _signingKeys.Add((keyId, ECDsa.Create(ECCurve.NamedCurves.nistP256)));
        if (_signingKeys.Count > 2)
        {
            _signingKeys[0].Key.Dispose();
            _signingKeys.RemoveAt(0);
        }
    }

    /// <summary>A token signed by the key published before the current one.</summary>
    public string MintWithPreviousKey(string instanceId, string thumbprint) =>
        Mint(instanceId, thumbprint, keyId: _signingKeys[0].KeyId, signWith: _signingKeys[0].Key);

    /// <summary>
    /// Checks a proof as the relay does and returns the thumbprint of the key that made it. Throws
    /// on anything the relay refuses, so the test fails at the request that was wrong.
    /// </summary>
    public string VerifyProof(string? proof, string method, Uri target, string? accessToken)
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
        Math.Abs(claims["iat"]!.GetValue<long>() - _time.GetUtcNow().ToUnixTimeSeconds()).Should().BeLessThanOrEqualTo(60);

        if (accessToken is null)
            claims.ContainsKey("ath").Should().BeFalse();
        else
            claims["ath"]!.GetValue<string>().Should().Be(Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(accessToken))));

        return Thumbprint(jwk["x"]!.GetValue<string>(), jwk["y"]!.GetValue<string>());
    }

    public static string Thumbprint(string x, string y) =>
        Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes($$"""{"crv":"P-256","kty":"EC","x":"{{x}}","y":"{{y}}"}""")));

    /// <summary>Checks a token-carrying request: the token is current, names the proof's key, and the proof binds it.</summary>
    private string? CheckEntitled(string? authorization, string thumbprint)
    {
        if (authorization is null || !authorization.StartsWith("DPoP ", StringComparison.Ordinal))
            return "invalid_token";
        var token = authorization["DPoP ".Length..];
        var claims = JsonNode.Parse(Base64Url.DecodeFromChars(token.Split('.')[1]))!.AsObject();
        if (claims["cnf"]!["jkt"]!.GetValue<string>() != thumbprint
            || claims["exp"]!.GetValue<long>() <= _time.GetUtcNow().ToUnixTimeSeconds())
        {
            return "invalid_token";
        }

        return Instances.ContainsValue(thumbprint) ? null : "unknown_key";
    }

    private async Task<HttpResponseMessage> AnswerAsync(HttpRequestMessage request)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync();
        var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value));
        var path = request.RequestUri!.AbsolutePath.TrimStart('/');
        Requests.Enqueue(new RecordedRequest(request.Method.Method, path, headers, body));

        if (Unreachable)
            throw new HttpRequestException("The relay cannot be reached.");

        if (path == RelayProtocol.JwksPath)
            return Json(HttpStatusCode.OK, KeySet());

        var authorization = request.Headers.Authorization is { } auth ? $"{auth.Scheme} {auth.Parameter}" : null;
        var token = authorization?["DPoP ".Length..];
        var thumbprint = VerifyProof(
            request.Headers.TryGetValues("DPoP", out var proofs) ? proofs.Single() : null,
            request.Method.Method, request.RequestUri, token);

        if (Refusals.TryDequeue(out var refusal))
        {
            var refused = Json(refusal.Status, $$"""{"error":"{{refusal.Error}}"}""");
            if (refusal.RetryAfter is { } wait)
                refused.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(wait);
            return refused;
        }

        switch (request.Method.Method, path)
        {
            case ("POST", RelayProtocol.DeviceAuthorizationPath):
            {
                var json = JsonNode.Parse(body)!.AsObject();
                var publicJwk = json["public_jwk"]!.AsObject();
                Thumbprint(publicJwk["x"]!.GetValue<string>(), publicJwk["y"]!.GetValue<string>())
                    .Should().Be(thumbprint, "public_jwk must equal the proof's jwk");
                var code = $"device-{++_nextCode}";
                _codes[code] = new PendingCode(thumbprint, json["instance_id"]?.GetValue<string>());
                return Json(HttpStatusCode.OK, $$"""
                    {"device_code":"{{code}}","user_code":"WDJB-MJHT","verification_uri":"{{BaseUrl}}/device",
                     "verification_uri_complete":"{{BaseUrl}}/device?user_code=WDJB-MJHT","expires_in":900,"interval":5}
                    """);
            }

            case ("POST", RelayProtocol.TokenPath):
            {
                var json = JsonNode.Parse(body)!.AsObject();
                json["grant_type"]!.GetValue<string>().Should().Be(RelayProtocol.DeviceCodeGrantType);
                var code = _codes[json["device_code"]!.GetValue<string>()];
                code.Thumbprint.Should().Be(thumbprint, "the token endpoint takes a proof from the key that started the code");
                var answer = TokenAnswers.TryDequeue(out var next) ? next : RelayProtocol.Errors.AuthorizationPending;
                if (answer != Approve)
                    return Json(HttpStatusCode.BadRequest, $$"""{"error":"{{answer}}"}""");

                // A reconnect of an instance the relay no longer has registers a new one.
                var instanceId = code.InstanceId is { } known && Instances.ContainsKey(known)
                    ? known
                    : $"inst-{++_nextInstance}";
                Instances[instanceId] = thumbprint;
                foreach (var socket in OpenSockets.Where(s => s.InstanceId == instanceId).ToList())
                    await socket.CloseAsync(RelayProtocol.CloseCodes.Replaced);
                return Json(HttpStatusCode.OK, $$"""{"instance_id":"{{instanceId}}","entitlement":"{{MintFor(instanceId)}}"}""");
            }

            case ("GET", RelayProtocol.EntitlementPath):
            {
                var instance = Instances.FirstOrDefault(i => i.Value == thumbprint).Key;
                return instance is null
                    ? Json(HttpStatusCode.Unauthorized, """{"error":"unknown_key"}""")
                    : Json(HttpStatusCode.OK, $$"""{"entitlement":"{{MintFor(instance)}}"}""");
            }

            case ("DELETE", RelayProtocol.InstancePath):
            {
                if (CheckEntitled(authorization, thumbprint) is { } error)
                    return Json(HttpStatusCode.Unauthorized, $$"""{"error":"{{error}}"}""");
                var instance = Instances.First(i => i.Value == thumbprint).Key;
                Instances.Remove(instance);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            default:
                return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class Wire(FakeRelay relay) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            relay.AnswerAsync(request);
    }

    public List<RelaySocketPeer> OpenSockets { get; } = [];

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
                    app.Run(async context =>
                    {
                        var instanceId = context.Request.Headers["X-Test-Instance"].ToString();
                        using var socket = await context.WebSockets.AcceptWebSocketAsync();
                        var peer = new RelaySocketPeer(socket, instanceId);
                        OpenSockets.Add(peer);
                        await Sockets.Writer.WriteAsync(peer);
                        await peer.Closed.Task;
                    });
                }))
            .StartAsync();
        return _socketHost.GetTestServer();
    }

    private sealed class Connector(FakeRelay relay) : IRelaySocketConnector
    {
        public async Task<WebSocket> ConnectAsync(Uri uri, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        {
            if (relay.Unreachable)
                throw new HttpRequestException("The relay cannot be reached.");

            uri.Scheme.Should().Be("wss");
            uri.AbsolutePath.Should().Be("/" + RelayProtocol.SocketPath);
            var authorization = headers["Authorization"];
            var thumbprint = relay.VerifyProof(headers["DPoP"], "GET", uri, authorization["DPoP ".Length..]);

            if (relay.HandshakeRefusal is { } refusal)
            {
                if (--relay.HandshakeRefusalTimes <= 0)
                {
                    relay.HandshakeRefusal = null;
                    relay.HandshakeRefusalTimes = 1;
                }

                throw new RelayHandshakeRefusedException(refusal);
            }

            if (relay.CheckEntitled(authorization, thumbprint) is not null)
                throw new RelayHandshakeRefusedException(HttpStatusCode.Unauthorized);

            var server = await relay.SocketServerAsync();
            var client = server.CreateWebSocketClient();
            var instanceId = relay.Instances.First(i => i.Value == thumbprint).Key;
            client.ConfigureRequest = request => request.Headers["X-Test-Instance"] = instanceId;
            return await client.ConnectAsync(new Uri("ws://localhost/" + RelayProtocol.SocketPath), ct);
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var socket in OpenSockets)
            socket.Closed.TrySetResult();
        if (_socketHost is not null)
        {
            await _socketHost.StopAsync();
            _socketHost.Dispose();
        }

        foreach (var (_, key) in _signingKeys)
            key.Dispose();
    }
}

/// <summary>One socket as the relay holds it: read what the instance sent, send frames, close with a code.</summary>
internal sealed class RelaySocketPeer(WebSocket socket, string instanceId)
{
    public string InstanceId { get; } = instanceId;

    public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task SendAsync(string json) =>
        await socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None);

    /// <summary>The next text frame the instance sent, as JSON.</summary>
    public async Task<JsonObject> ReceiveAsync(TimeSpan? timeout = null)
    {
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(10));
        var buffer = new byte[16 * 1024];
        var result = await socket.ReceiveAsync(buffer, cts.Token);
        result.MessageType.Should().Be(WebSocketMessageType.Text);
        return JsonNode.Parse(buffer.AsSpan(0, result.Count))!.AsObject();
    }

    public async Task CloseAsync(int code)
    {
        if (socket.State == WebSocketState.Open)
            await socket.CloseOutputAsync((WebSocketCloseStatus)code, null, CancellationToken.None);
        Closed.TrySetResult();
    }
}
