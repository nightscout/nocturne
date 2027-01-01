using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Nocturne.Core.Constants;

namespace Nocturne.Infrastructure.Apns;

/// <summary>Sends one push to Apple, with the key of any team.</summary>
public interface IApnsClient
{
    /// <summary>
    /// Every way in which a push can fail is in the result. It throws only when <paramref name="ct"/> is
    /// cancelled.
    /// </summary>
    Task<ApnsResult> SendAsync(ApnsPush push, CancellationToken ct);
}

/// <inheritdoc cref="IApnsClient"/>
/// <remarks>
/// <para>
/// One instance serves the whole process, since it holds the connections and the signed tokens. It must not send
/// through a client of <c>IHttpClientFactory</c>, which replaces its connections every two minutes: Apple wants them
/// open for hours, and one team on each.
/// </para>
/// <para>
/// A push without an answer is sent a second time. Apple can have taken the first one, with only its answer lost, and
/// the device then gets the same push twice: an alert can sound twice. <see cref="ApnsPush.CollapseId"/> makes the
/// second one replace the first on the screen, but it can still sound again. A push that must not come twice has
/// <see cref="ApnsPush.SendsOnce"/>, or carries an id of its own in the payload, for the app to know it by. An answer from Apple, whatever it says, is not tried
/// again here: when to do that is for the caller to decide, by <see cref="ApnsResult.Reason"/> and
/// <see cref="ApnsResult.RetryAfter"/>.
/// </para>
/// <para>
/// The push token is part of the address, so telemetry gets the address without it
/// (<see cref="OutboundTelemetry.DisplayUrl"/>).
/// </para>
/// </remarks>
public sealed class ApnsClient : IApnsClient, IDisposable
{
    internal const string ProductionHost = "api.push.apple.com";
    internal const string SandboxHost = "api.sandbox.push.apple.com";

    private const int Attempts = 2;
    private const int MaxAnswerBytes = 16 * 1024;

    /// <summary>
    /// For one value, far above any real one. The runtime does not send headers that are too large, and that would
    /// look like a push without an answer.
    /// </summary>
    private const int MaxValueLength = 1024;

    /// <summary>For one try. It is longer than a dead connection needs to show (<see cref="CreateHandler"/>).</summary>
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(7);

    private static readonly SearchValues<char> HeaderCharacters =
        SearchValues.Create(Enumerable.Range('!', '~' - '!' + 1).Select(c => (char)c).ToArray());

    private readonly TimeProvider _time;
    private readonly ProviderTokens _tokens;
    private readonly ApnsConnections _connections;

    /// <param name="handler">
    /// Makes the handler of each new pool. A test gives one that leads to its own server and starts from
    /// <see cref="CreateHandler"/>.
    /// </param>
    public ApnsClient(TimeProvider time, Func<SocketsHttpHandler>? handler = null)
        : this(time, handler, maxPools: 256, maxTokens: 1024)
    {
    }

    internal ApnsClient(TimeProvider time, Func<SocketsHttpHandler>? handler, int maxPools, int maxTokens)
    {
        handler ??= CreateHandler;
        _time = time;
        _tokens = new ProviderTokens(time, maxTokens);
        _connections = new ApnsConnections(() => new HttpMessageInvoker(new RealAddress(handler())), maxPools);
    }

    /// <summary>The settings of a connection to Apple.</summary>
    /// <remarks>
    /// While a push waits for its answer, a connection that is silent for one second gets a ping, and closes when
    /// that has no answer in three more. A network can drop an idle connection without a word. The first try then ends
    /// before <see cref="AttemptTimeout"/>, and the second one has a new connection. The runtime looks at both times
    /// once a second, so each can take a second longer.
    /// </remarks>
    public static SocketsHttpHandler CreateHandler() => new()
    {
        ConnectTimeout = TimeSpan.FromSeconds(6),
        KeepAlivePingPolicy = HttpKeepAlivePingPolicy.WithActiveRequests,
        KeepAlivePingDelay = TimeSpan.FromSeconds(1),
        KeepAlivePingTimeout = TimeSpan.FromSeconds(3),
        PooledConnectionIdleTimeout = TimeSpan.FromHours(12),
        // Apple takes a topic that is new in a team only on a connection that is newer.
        PooledConnectionLifetime = TimeSpan.FromHours(24),
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.None,
        UseCookies = false,
    };

    /// <inheritdoc />
    public async Task<ApnsResult> SendAsync(ApnsPush push, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (HostOf(push.Environment) is not { } host)
            return Invalid("the environment is neither production nor sandbox");
        if (WhyUnsendable(push) is { } why)
            return Invalid(why);

        var key = KeyIdentity.Of(push.Key);
        if (_tokens.For(key, push.Key) is not { } token)
        {
            return new ApnsResult(
                ApnsOutcome.UnreadableKey,
                Detail: "the private key is not a PKCS #8 key on the P-256 curve, as in Apple's .p8 file");
        }

        var attempts = push.SendsOnce ? 1 : Attempts;
        var met = new List<string>(attempts);
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            using var limit = new CancellationTokenSource(AttemptTimeout, _time);
            using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
            try
            {
                using var connection = await _connections.RentAsync(new ConnectionIdentity(host, key), either.Token);
                using var request = Request(host, push, token.Jwt);
                using var response = await connection.Invoker.SendAsync(request, either.Token);
                if (response.StatusCode == HttpStatusCode.Forbidden)
                    _tokens.Refused(key, token);
                return await ReadAsync(response, either.Token, ct);
            }
            catch (HttpRequestException e)
            {
                met.Add(e.InnerException is SocketException socket
                    ? $"{e.HttpRequestError} ({socket.SocketErrorCode})"
                    : e.HttpRequestError.ToString());
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                met.Add("no answer in time");
            }
        }

        return new ApnsResult(ApnsOutcome.NoAnswer, Detail: string.Join("; then ", met));
    }

    /// <summary>The caller stops sending before it disposes this: a push on its way is cut off, and can throw.</summary>
    public void Dispose() => _connections.Dispose();

    private static ApnsResult Invalid(string why) => new(ApnsOutcome.InvalidPush, Detail: why);

    private static string? HostOf(string environment) => environment switch
    {
        ApnsEnvironment.Production => ProductionHost,
        ApnsEnvironment.Sandbox => SandboxHost,
        _ => null,
    };

    /// <summary>
    /// What would never get to Apple, or would get there as another request. What Apple itself judges, such as the
    /// length of the collapse id, is left to Apple's answer.
    /// </summary>
    private static string? WhyUnsendable(ApnsPush push)
    {
        if (push.Token.Length is 0 or > MaxValueLength || !push.Token.All(char.IsAsciiHexDigit))
            return "the push token is not in hexadecimal digits, or is too long";
        if (!Fits(push.Topic))
            return "the topic is not a header value";
        if (!Fits(push.PushType))
            return "the push type is not a header value";
        if (push.CollapseId is { } id && !Fits(id))
            return "the collapse id is not a header value";
        return null;

        static bool Fits(string value) => value.Length is > 0 and <= MaxValueLength && !value.AsSpan().ContainsAnyExcept(HeaderCharacters);
    }

    private static HttpRequestMessage Request(string host, ApnsPush push, string jwt)
    {
        var shown = $"https://{host}/3/device/hidden";
        var request = new HttpRequestMessage(HttpMethod.Post, shown)
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes(push.Payload))
            {
                Headers = { ContentType = new MediaTypeHeaderValue("application/json") },
            },
        };
        request.Options.Set(OutboundTelemetry.DisplayUrl, shown);
        request.Options.Set(RealAddress.Key, new Uri($"https://{host}/3/device/{push.Token}"));

        Add("authorization", $"bearer {jwt}");
        Add("apns-topic", push.Topic);
        Add("apns-push-type", push.PushType);
        Add("apns-priority", ((int)push.Priority).ToString(CultureInfo.InvariantCulture));
        if (push.Expiration is { } expiration)
            Add("apns-expiration", expiration.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
        if (push.CollapseId is { } id)
            Add("apns-collapse-id", id);
        return request;

        void Add(string name, string value) => request.Headers.TryAddWithoutValidation(name, value);
    }

    private async Task<ApnsResult> ReadAsync(HttpResponseMessage response, CancellationToken either, CancellationToken ct)
    {
        var id = response.Headers.TryGetValues("apns-id", out var ids) ? ids.FirstOrDefault() : null;
        var status = (int)response.StatusCode;
        if (response.IsSuccessStatusCode)
            return new ApnsResult(ApnsOutcome.Accepted, status, ApnsId: id);

        string? reason = null;
        DateTimeOffset? since = null;
        try
        {
            await response.Content.LoadIntoBufferAsync(MaxAnswerBytes, either);
            await using var body = await response.Content.ReadAsStreamAsync(either);
            using var document = await JsonDocument.ParseAsync(body, cancellationToken: either);
            (reason, since) = Refusal(document.RootElement);
        }
        // Apple refused, and the status says so also without a reason. A second try would be a second push. JSON text
        // that is not valid Unicode is an InvalidOperationException.
        catch (Exception e) when (e is JsonException or InvalidOperationException or HttpRequestException or IOException)
        {
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
        }

        return new ApnsResult(
            ApnsOutcome.Refused, status, reason, since, RetryAfter(response.Headers.RetryAfter), id);
    }

    private static (string? Reason, DateTimeOffset? Since) Refusal(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object)
            return (null, null);

        var reason = body.TryGetProperty("reason", out var word) && word.ValueKind == JsonValueKind.String
            ? word.GetString()
            : null;
        // Milliseconds, beside a 410 only.
        var since = body.TryGetProperty("timestamp", out var stamp)
            && stamp.ValueKind == JsonValueKind.Number
            && stamp.TryGetInt64(out var milliseconds)
            && milliseconds >= 0
            && milliseconds <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()
                ? DateTimeOffset.FromUnixTimeMilliseconds(milliseconds)
                : (DateTimeOffset?)null;
        return (reason, since);
    }

    private TimeSpan? RetryAfter(RetryConditionHeaderValue? header)
    {
        var wait = header?.Delta ?? header?.Date - _time.GetUtcNow();
        return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
    }

    /// <summary>
    /// Gives a request the address with the push token in it, below the place where the runtime writes the address of
    /// each request to its events.
    /// </summary>
    private sealed class RealAddress(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public static readonly HttpRequestOptionsKey<Uri> Key = new("Nocturne.Apns.RealAddress");

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            request.RequestUri = request.Options.TryGetValue(Key, out var address) ? address : request.RequestUri;
            return base.SendAsync(request, ct);
        }
    }
}
