using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;

namespace Nocturne.Tests.Shared.Apns;

/// <summary>A push as it came to <see cref="FakeAppleServer"/>.</summary>
/// <param name="Connection">Tells the connections apart.</param>
public sealed record ReceivedPush(
    string Connection,
    string Protocol,
    string Method,
    string Host,
    string Path,
    IReadOnlyDictionary<string, string> Headers,
    string Body);

/// <summary>
/// Apple's push service on this machine, for the tests of everything that sends to it: HTTP/2 with TLS, under Apple's
/// host names, in both environments.
/// </summary>
/// <remarks>
/// <para>
/// A test sends through a client whose handler went through <see cref="Lead"/>. The client then uses Apple's real
/// addresses, and each connection ends here, so that nothing can get to Apple.
/// </para>
/// <para>
/// It judges a push as Apple's documentation says (<see href="https://developer.apple.com/documentation/usernotifications/establishing-a-token-based-connection-to-apns"/>):
/// a signed token of a key that it knows (<see cref="Trust"/>), not more than an hour old, and on each connection one
/// team, one key, and no new token within twenty minutes. Apple also takes keys that belong together on a connection;
/// this server knows no such keys. Apple does not say which reason a second team gets. This
/// server says <c>InvalidProviderToken</c>. A push that passes gets the answer of <see cref="Answer"/>, or a 200.
/// </para>
/// </remarks>
public sealed class FakeAppleServer : IAsyncDisposable
{
    private const string ProductionHost = "api.push.apple.com";
    private const string SandboxHost = "api.sandbox.push.apple.com";

    private readonly WebApplication _app;
    private readonly X509Certificate2 _certificate;
    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _stopping = new();
    private readonly ConcurrentDictionary<(string Team, string Key), ECDsa> _keys = new();
    private readonly ConcurrentQueue<ReceivedPush> _received = new();
    private readonly ConcurrentQueue<CuttableStream> _streams = new();
    private readonly ConcurrentDictionary<string, First> _connections = new();
    private int _port;
    private int _abandoned;

    /// <summary>What the first good push of a connection ties it to.</summary>
    private sealed record First(string Team, string Key)
    {
        public (string Jwt, long IssuedAt) Token { get; set; }
    }

    private FakeAppleServer(TimeProvider time, HttpProtocols protocols)
    {
        _time = time;
        _certificate = Certificate();

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrelHttpsConfiguration();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            kestrel.Listen(IPAddress.Loopback, 0, listen =>
            {
                listen.Protocols = protocols;
                listen.UseHttps(_certificate);
            });
        });
        _app = builder.Build();
        _app.Run(HandleAsync);
    }

    /// <param name="time">The clock that the age of a signed token is measured with.</param>
    /// <param name="protocols">Apple speaks HTTP/2 only. Another value is for a test of what a client does without it.</param>
    public static async Task<FakeAppleServer> StartAsync(
        TimeProvider? time = null, HttpProtocols protocols = HttpProtocols.Http2)
    {
        var server = new FakeAppleServer(time ?? TimeProvider.System, protocols);
        await server._app.StartAsync();
        server._port = new Uri(server._app.Urls.Single()).Port;
        return server;
    }

    /// <summary>Every push so far, also those that were refused, in their order.</summary>
    public IReadOnlyList<ReceivedPush> Received => [.. _received];

    /// <summary>How many pushes the client gave up on while they waited for their answer.</summary>
    public int Abandoned => Volatile.Read(ref _abandoned);

    /// <summary>How many connections were made, also those that sent nothing.</summary>
    public int Connections => _streams.Count;

    /// <summary>How many connections are open on the side of the client.</summary>
    public int OpenConnections => _streams.Count(stream => !stream.IsClosed);

    /// <summary>
    /// The answer for each push that Apple's own rules let through. Null, or an answer of null, is a 200. It can wait,
    /// which holds the push open.
    /// </summary>
    public Func<ReceivedPush, Task<AppleAnswer?>>? Answer { get; set; }

    /// <summary>Makes a key of a team, as in a developer account, and knows it from then on.</summary>
    /// <returns>The PKCS #8 bytes of the private key.</returns>
    public byte[] MakeKey(string team, string keyId)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Trust(team, keyId, key);
        return key.ExportPkcs8PrivateKey();
    }

    /// <summary>Takes tokens of <paramref name="team"/> that this key signed.</summary>
    public void Trust(string team, string keyId, ECDsa key) =>
        _keys[(team, keyId)] = ECDsa.Create(key.ExportParameters(includePrivateParameters: false));

    /// <summary>Leads each connection of a handler here, and makes it trust the certificate of this server.</summary>
    public SocketsHttpHandler Lead(SocketsHttpHandler handler)
    {
        handler.UseProxy = false;
        handler.ConnectCallback = async (context, ct) =>
        {
            if (context.DnsEndPoint is not { Host: ProductionHost or SandboxHost, Port: 443 })
                throw new InvalidOperationException($"{context.DnsEndPoint} is not an address of Apple");
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(IPAddress.Loopback, _port, ct);
            }
            catch
            {
                socket.Dispose();
                throw;
            }

            var stream = new CuttableStream(new NetworkStream(socket, ownsSocket: true));
            _streams.Enqueue(stream);
            return stream;
        };
        handler.SslOptions = new SslClientAuthenticationOptions
        {
            CertificateChainPolicy = new X509ChainPolicy
            {
                TrustMode = X509ChainTrustMode.CustomRootTrust,
                CustomTrustStore = { _certificate },
                RevocationMode = X509RevocationMode.NoCheck,
            },
        };
        return handler;
    }

    /// <summary>
    /// Loses every connection that is open now, as a network does that drops one without a word: nothing arrives on
    /// either side, and neither side is told.
    /// </summary>
    public void LoseConnections()
    {
        foreach (var stream in _streams)
            stream.Cut();
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        await _app.DisposeAsync();
        foreach (var key in _keys.Values)
            key.Dispose();
        _certificate.Dispose();
        _stopping.Dispose();
    }

    private async Task HandleAsync(HttpContext context)
    {
        using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
        var push = new ReceivedPush(
            context.Connection.Id,
            context.Request.Protocol,
            context.Request.Method,
            context.Request.Host.Value ?? "",
            context.Request.Path.Value ?? "",
            context.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase),
            await reader.ReadToEndAsync(context.RequestAborted));
        _received.Enqueue(push);

        var answer = Judge(push);
        if (answer is null && Answer is { } ask)
        {
            using var over = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, _stopping.Token);
            try
            {
                answer = await ask(push).WaitAsync(over.Token);
            }
            catch (OperationCanceledException)
            {
                if (context.RequestAborted.IsCancellationRequested)
                    Interlocked.Increment(ref _abandoned);
                context.Abort();
                return;
            }
        }

        await (answer ?? AppleAnswer.Accepted).WriteAsync(context);
    }

    private AppleAnswer? Judge(ReceivedPush push)
    {
        if (push.Headers.GetValueOrDefault("authorization") is not { } header
            || !header.StartsWith("bearer ", StringComparison.Ordinal))
        {
            return AppleAnswer.Refusal(403, "MissingProviderToken");
        }

        var jwt = header["bearer ".Length..];
        if (Read(jwt) is not { } token)
            return AppleAnswer.Refusal(403, "InvalidProviderToken");
        if (Math.Abs(_time.GetUtcNow().ToUnixTimeSeconds() - token.IssuedAt) > 3600)
            return AppleAnswer.Refusal(403, "ExpiredProviderToken");

        var first = _connections.GetOrAdd(
            push.Connection, _ => new First(token.Team, token.Key) { Token = (jwt, token.IssuedAt) });
        lock (first)
        {
            if (first.Team != token.Team)
                return AppleAnswer.Refusal(403, "InvalidProviderToken");
            if (first.Key != token.Key)
                return AppleAnswer.Refusal(403, "UnrelatedKeyIdInToken");
            if (first.Token.Jwt != jwt)
            {
                if (token.IssuedAt - first.Token.IssuedAt < 20 * 60)
                    return AppleAnswer.Refusal(429, "TooManyProviderTokenUpdates");
                first.Token = (jwt, token.IssuedAt);
            }
        }

        return null;
    }

    private (string Team, string Key, long IssuedAt)? Read(string jwt)
    {
        var parts = jwt.Split('.');
        if (parts.Length != 3)
            return null;
        try
        {
            return Read(parts);
        }
        catch (Exception e) when (e is FormatException or JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return null;
        }
    }

    private (string Team, string Key, long IssuedAt)? Read(string[] parts)
    {
        using var header = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[0]));
        using var claims = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[1]));
        var team = claims.RootElement.GetProperty("iss").GetString()!;
        var keyId = header.RootElement.GetProperty("kid").GetString()!;
        var signed = Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}");
        if (header.RootElement.GetProperty("alg").GetString() != "ES256" || !_keys.TryGetValue((team, keyId), out var key))
            return null;
        lock (key)
        {
            if (!key.VerifyData(signed, Base64Url.DecodeFromChars(parts[2]), HashAlgorithmName.SHA256))
                return null;
        }

        return (team, keyId, claims.RootElement.GetProperty("iat").GetInt64());
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=Fake Apple for tests", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(ProductionHost);
        names.AddDnsName(SandboxHost);
        request.CertificateExtensions.Add(names.Build());
        using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        // Windows serves TLS only with a key that was loaded from a store or a file.
        return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12), password: null);
    }

    /// <summary>A connection that a test can lose. After that it takes what is written, and never has anything to read.</summary>
    private sealed class CuttableStream(Stream inner) : Stream
    {
        private readonly CancellationTokenSource _cut = new();

        public bool IsClosed { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public void Cut() => _cut.Cancel();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, _cut.Token);
            try
            {
                var read = await inner.ReadAsync(buffer, either.Token);
                if (!_cut.IsCancellationRequested)
                    return read;
            }
            catch (OperationCanceledException) when (_cut.IsCancellationRequested && !ct.IsCancellationRequested)
            {
            }

            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) =>
            _cut.IsCancellationRequested ? ValueTask.CompletedTask : inner.WriteAsync(buffer, ct);

        public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);

        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            IsClosed = true;
            if (disposing)
                inner.Dispose();
            base.Dispose(disposing);
        }
    }
}

/// <summary>What <see cref="FakeAppleServer"/> says to a push.</summary>
public sealed class AppleAnswer
{
    private readonly int _status;
    private readonly string? _body;
    private readonly string? _retryAfter;
    private readonly End _end;

    private enum End { Whole, BreaksOff, Stalls }

    private AppleAnswer(int status, string? body = null, string? retryAfter = null, End end = End.Whole)
    {
        _status = status;
        _body = body;
        _retryAfter = retryAfter;
        _end = end;
    }

    public static AppleAnswer Accepted { get; } = new(200);

    /// <param name="timestamp">Beside a 410: when the push token was no longer valid.</param>
    /// <param name="retryAfter">The value of <c>Retry-After</c>, as seconds or as a date.</param>
    public static AppleAnswer Refusal(
        int status, string reason, DateTimeOffset? timestamp = null, string? retryAfter = null)
    {
        var stamp = timestamp?.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        return new(status, stamp is null ? $$"""{"reason":"{{reason}}"}""" : $$"""{"reason":"{{reason}}","timestamp":{{stamp}}}""", retryAfter);
    }

    /// <summary>A status with any body, for what Apple's documentation does not foresee.</summary>
    public static AppleAnswer Raw(int status, string body) => new(status, body);

    /// <summary>The status comes, and the connection ends before the body does.</summary>
    public static AppleAnswer BrokenOff(int status) => new(status, """{"reason":""", end: End.BreaksOff);

    /// <summary>The status comes, and the rest of the body never does.</summary>
    public static AppleAnswer Stalled(int status) => new(status, """{"reason":""", end: End.Stalls);

    /// <summary>No answer comes, until the client gives up.</summary>
    public static Task<AppleAnswer?> Silence { get; } = new TaskCompletionSource<AppleAnswer?>().Task;

    internal async Task WriteAsync(HttpContext context)
    {
        context.Response.StatusCode = _status;
        context.Response.Headers["apns-id"] = Guid.NewGuid().ToString();
        if (_retryAfter is not null)
            context.Response.Headers.RetryAfter = _retryAfter;
        if (_body is null)
            return;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(_body);
        if (_end == End.Whole)
            return;
        await context.Response.Body.FlushAsync();
        if (_end == End.Stalls)
            await Task.Delay(Timeout.Infinite, context.RequestAborted).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        context.Abort();
    }
}
