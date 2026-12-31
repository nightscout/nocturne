using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Nocturne.API.Configuration;
using Nocturne.Core.Models;
using Nocturne.Services.Push.Contracts;

namespace Nocturne.API.Services.AppPush;

/// <summary>
/// Sends pushes through the push service of the app's publisher, which holds the key of Apple
/// (<see cref="PushRequest"/>). It is off until the operator sets an address and a key.
/// </summary>
/// <remarks>
/// <para>
/// It sends each push one time. A fault that concerns every push holds back the next ones for
/// <see cref="HoldAfterFault"/>, so a service that is down gets a request now and then, and the pushes that wait keep
/// their gap. A fault of Apple holds back only the pushes to the same one of Apple's two services: the other one works
/// by itself, and a key can belong to one of them only.
/// </para>
/// <para>
/// No text of an exception or of an answer goes to the log. An address or a body in it can hold a token.
/// </para>
/// </remarks>
internal sealed class PushServiceSender : IAppPushSender
{
    internal const string HttpClientName = "push-service";

    /// <summary>Longer than the service takes to answer, or nobody would know what became of the push.</summary>
    internal static readonly TimeSpan Timeout = PushRoutes.LongestAnswer + TimeSpan.FromSeconds(5);

    internal static readonly TimeSpan HoldAfterFault = TimeSpan.FromMinutes(1);

    /// <summary>The longest wait that an answer can ask for. A wrong header must not turn the pushes off.</summary>
    internal static readonly TimeSpan LongestHold = TimeSpan.FromMinutes(5);

    /// <summary>Room for every answer of the service, and not for the page of something else at its address.</summary>
    internal const int LongestBody = 16 * 1024;

    private readonly IHttpClientFactory _http;
    private readonly TimeProvider _time;
    private readonly Uri? _endpoint;
    private readonly AuthenticationHeaderValue? _key;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, DateTimeOffset> _heldAtApple = new(StringComparer.Ordinal);
    private DateTimeOffset? _held;

    public PushServiceSender(
        IHttpClientFactory http, IOptions<AppPushOptions> options, TimeProvider time, ILogger<PushServiceSender> logger)
    {
        _http = http;
        _time = time;
        var (url, key) = (options.Value.Service.Url?.Trim(), options.Value.Service.Key?.Trim());
        if (string.IsNullOrEmpty(url))
            return;

        // A server with a wrong setting here still has to start: its alerts do not depend on the widgets.
        if (EndpointAt(url) is not { } endpoint)
            logger.LogError("AppPush:Service:Url is not an http or https address without a query or a user, so no push is sent");
        else if (string.IsNullOrEmpty(key) || !key.All(c => c is > ' ' and <= '~'))
            logger.LogError("AppPush:Service:Key is empty or has a character that a header cannot hold, so no push is sent");
        else
            (_endpoint, _key) = (endpoint, new AuthenticationHeaderValue("Bearer", key));
    }

    public bool CanSend => _endpoint is not null;

    public DateTimeOffset? HeldUntil(string environment)
    {
        lock (_gate)
            return _heldAtApple.TryGetValue(environment, out var atApple) ? TimeBounds.Later(atApple, _held) : _held;
    }

    public async Task<AppPushResult> SendAsync(AppPush push, CancellationToken ct)
    {
        if (_endpoint is null)
            return new(AppPushOutcome.Failed, Detail: "off");

        using var timeout = new CancellationTokenSource(Timeout, _time);
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try
        {
            using var client = _http.CreateClient(HttpClientName);
            using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint)
            {
                Content = JsonContent.Create(new PushRequest
                {
                    Kind = push.Kind,
                    AppId = push.AppId,
                    Environment = push.Environment,
                    Token = push.Token,
                    LifetimeSeconds = (int)push.Lifetime.TotalSeconds,
                    CollapseId = push.CollapseId,
                    LiveActivity = push.LiveActivity,
                }),
            };
            request.Headers.Authorization = _key;
            using var response = await client.SendAsync(request, bound.Token);
            var body = await response.Content.ReadAsByteArrayAsync(bound.Token);
            return response.StatusCode == HttpStatusCode.OK
                ? Read(Parse<PushAnswer>(body), push)
                : Read(response, Parse<PushRefusal>(body));
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            return Fault(ex switch
            {
                OperationCanceledException => "no answer in time",
                HttpRequestException http => http.HttpRequestError.ToString(),
                _ => ex.GetType().Name,
            });
        }
    }

    private AppPushResult Read(PushAnswer? answer, AppPush push)
    {
        var environment = push.Environment;
        var detail = $"Apple: {answer?.Status} {Word(answer?.Reason)}";
        return answer switch
        {
            { Outcome: PushOutcomes.Accepted } => new(AppPushOutcome.Sent),
            { Outcome: PushOutcomes.Refused, Reason: "Unregistered" or "BadDeviceToken" } =>
                new(AppPushOutcome.DeadToken, Since(answer.TokenInvalidSinceMills), detail),
            // The token of an activity ends with it.
            { Outcome: PushOutcomes.Refused, Reason: "ExpiredToken" } when push.LiveActivity is { Event: LiveActivityEvents.Update } =>
                new(AppPushOutcome.DeadToken, Since(answer.TokenInvalidSinceMills), detail),
            // A 403 is about the key of the service, and the 5xx and this 429 are about Apple. Every other refusal is
            // about this push, also the 429 for too many pushes to one phone.
            { Outcome: PushOutcomes.Refused, Status: 403 or >= 500 }
                or { Outcome: PushOutcomes.Refused, Reason: "TooManyProviderTokenUpdates" } =>
                Fault(detail, Seconds(answer.RetryAfterSeconds), environment) with { Outcome = AppPushOutcome.Refused },
            { Outcome: PushOutcomes.Refused } => new(AppPushOutcome.Refused, Detail: detail),
            { Outcome: PushOutcomes.NoAnswer } => Fault("Apple: no answer", environment: environment),
            _ => Fault("an answer that is not one of a push service"),
        };
    }

    private AppPushResult Read(HttpResponseMessage response, PushRefusal? refusal)
    {
        var detail = $"{(int)response.StatusCode} {Word(refusal?.Code)}";
        var wait = response.Headers.RetryAfter is { } header
            ? header.Delta ?? header.Date - _time.GetUtcNow()
            : null;
        switch (refusal?.Code)
        {
            // Only this code says that nothing went to Apple. A 429 of something in between does not.
            case PushRefusals.TooManyRequests when response.StatusCode == HttpStatusCode.TooManyRequests:
                Hold(wait);
                return new(AppPushOutcome.TooMany, Detail: detail);
            case PushRefusals.InvalidRequest or PushRefusals.UnknownKind or PushRefusals.UnknownApp or PushRefusals.TooLarge:
                return new(AppPushOutcome.Refused, Detail: detail);
            default:
                return Fault(detail, wait);
        }
    }

    /// <summary>A fault of Apple's service for <paramref name="environment"/>, or with null one of the push service.</summary>
    private AppPushResult Fault(string detail, TimeSpan? wait = null, string? environment = null)
    {
        Hold(TimeBounds.Longer(wait ?? TimeSpan.Zero, HoldAfterFault), environment);
        return new(AppPushOutcome.Failed, Detail: detail);
    }

    private void Hold(TimeSpan? wait, string? environment = null)
    {
        var length = TimeBounds.Longer(TimeBounds.Shorter(wait ?? TimeSpan.Zero, LongestHold), TimeSpan.FromSeconds(1));
        var until = _time.GetUtcNow() + length;
        // Pushes run at the same time, and the longest wait counts.
        lock (_gate)
        {
            if (environment is null)
                _held = TimeBounds.Later(until, _held);
            else
                _heldAtApple[environment] = _heldAtApple.TryGetValue(environment, out var before) ? TimeBounds.Later(until, before) : until;
        }
    }

    private static TimeSpan? Seconds(long? seconds) =>
        seconds is { } given ? TimeSpan.FromSeconds(Math.Clamp(given, 0, (long)LongestHold.TotalSeconds)) : null;

    private static DateTimeOffset? Since(long? mills) =>
        mills is >= 0 and < 253_402_300_800_000 ? DateTimeOffset.FromUnixTimeMilliseconds(mills.Value) : null;

    /// <summary>A word of the service or of Apple. Anything else could be a part of the request that came back.</summary>
    private static string Word(string? text) =>
        text is { Length: > 0 and <= 40 } && text.All(char.IsAsciiLetter) ? text : "without a reason";

    private static T? Parse<T>(byte[] body) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(body);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static Uri? EndpointAt(string url) =>
        Uri.TryCreate(url.TrimEnd('/') + PushRoutes.Push, UriKind.Absolute, out var endpoint)
        && (endpoint.Scheme == Uri.UriSchemeHttps || endpoint.Scheme == Uri.UriSchemeHttp)
        && endpoint is { UserInfo: "", Query: "", Fragment: "" }
            ? endpoint
            : null;
}
