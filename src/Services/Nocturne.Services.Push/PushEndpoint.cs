using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Nocturne.Infrastructure.Apns;
using Nocturne.Services.Push.Contracts;

namespace Nocturne.Services.Push;

/// <summary>Answers one <see cref="PushRequest"/>.</summary>
/// <remarks>
/// No text of an exception goes to the caller or to the log: that of a JSON error can have a part of the body in it.
/// </remarks>
internal sealed class PushEndpoint(
    Callers callers, CallerLimits limits, AppleAccount apple, IApnsClient client, TimeProvider time, ILogger<PushEndpoint> log)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
    };

    public async Task<IResult> HandleAsync(HttpContext context)
    {
        if (callers.Find(context.Request.Headers.Authorization) is not { } caller)
            return Refuse(StatusCodes.Status401Unauthorized, PushRefusals.UnknownCaller, "the key is not one of a caller");

        using var room = limits.Enter(caller);
        if (!room.IsAcquired)
        {
            log.LogWarning("The caller {Caller} is over a limit", caller);
            var wait = room.TryGetMetadata(MetadataName.RetryAfter, out var asked) ? asked : TimeSpan.Zero;
            context.Response.Headers.RetryAfter =
                Math.Max(1, WholeSeconds(wait)).ToString(CultureInfo.InvariantCulture);
            return Refuse(StatusCodes.Status429TooManyRequests, PushRefusals.TooManyRequests, "too many requests, send again later");
        }

        try
        {
            var (request, refusal) = await ReadAsync(context.Request, context.RequestAborted);
            return refusal ?? await SendAsync(caller, request!, context.RequestAborted);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            return Results.Empty;
        }
    }

    private static async Task<(PushRequest? Request, IResult? Refusal)> ReadAsync(HttpRequest http, CancellationToken ct)
    {
        try
        {
            var body = await JsonSerializer.DeserializeAsync<JsonElement>(http.Body, Json, ct);
            // The kind comes first: a newer one can have fields that this service does not know.
            if (body.ValueKind == JsonValueKind.Object
                && body.TryGetProperty("kind", out var kind)
                && kind.ValueKind == JsonValueKind.String
                && !kind.ValueEquals(PushKinds.Widget)
                && !kind.ValueEquals(PushKinds.LiveActivity))
            {
                return (null, Refuse(
                    StatusCodes.Status400BadRequest, PushRefusals.UnknownKind,
                    $"this service does not know the kind; it knows {PushKinds.Widget} and {PushKinds.LiveActivity}"));
            }

            if (body.Deserialize<PushRequest>(Json) is { } request)
                return (request, null);
        }
        // JSON text that is not valid Unicode is an InvalidOperationException.
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
        }
        catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return (null, Refuse(StatusCodes.Status413PayloadTooLarge, PushRefusals.TooLarge, "the body is too large"));
        }
        catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status408RequestTimeout)
        {
            return (null, Refuse(StatusCodes.Status408RequestTimeout, PushRefusals.TooSlow, "the body came too slowly, send again"));
        }
        catch (BadHttpRequestException)
        {
        }

        return (null, Invalid("the body is not a push request in JSON, or has a field that does not belong to its kind"));
    }

    private async Task<IResult> SendAsync(string caller, PushRequest request, CancellationToken ct)
    {
        if (!apple.Allows(request.AppId))
            return Refuse(StatusCodes.Status403Forbidden, PushRefusals.UnknownApp, "this service does not send for the app");
        if (request.LifetimeSeconds is < 0 or > PushRequest.LongestLifetimeSeconds)
            return Invalid($"lifetimeSeconds is not from 0 to {PushRequest.LongestLifetimeSeconds}");
        if (WhyNotOfItsKind(request) is { } why)
            return Invalid(why);
        if (apple.Key is not { } key)
            return NotConfigured();

        var result = await client.SendAsync(Push(request, key), ct);
        Log(caller, request, result);
        return result.Outcome switch
        {
            ApnsOutcome.Accepted => Answer(PushOutcomes.Accepted, result),
            ApnsOutcome.Refused => Answer(PushOutcomes.Refused, result),
            ApnsOutcome.NoAnswer => Answer(PushOutcomes.NoAnswer, result),
            ApnsOutcome.InvalidPush => Invalid(result.Detail!),
            _ => NotConfigured(),
        };
    }

    private static string? WhyNotOfItsKind(PushRequest request) => request switch
    {
        { Kind: PushKinds.Widget, CollapseId: null } => "a widget push has a collapseId",
        { Kind: PushKinds.Widget, LiveActivity: not null } => "a widget push has no liveActivity",
        { Kind: PushKinds.LiveActivity, CollapseId: not null } => "a liveActivity push has no collapseId",
        { Kind: PushKinds.LiveActivity, LiveActivity: null } => "a liveActivity push has a liveActivity",
        { LiveActivity: { } activity } => LiveActivityPayload.WhyInvalid(activity),
        _ => null,
    };

    private ApnsPush Push(PushRequest request, ApnsKey key) =>
        request.LiveActivity is { } activity ? LiveActivity(request, activity, key) : Widget(request, key);

    /// <remarks>
    /// The headers and the body are those of Apple's page "Updating widgets with WidgetKit push notifications". It
    /// names no priority, which is Apple's own default of 10.
    /// </remarks>
    private ApnsPush Widget(PushRequest request, ApnsKey key) => new()
    {
        Key = key,
        Environment = request.Environment,
        Token = request.Token,
        Topic = $"{request.AppId}.push-type.widgets",
        PushType = "widgets",
        Priority = ApnsPriority.Immediate,
        Payload = """{"aps":{"content-changed":true}}""",
        Expiration = Expiration(request),
        CollapseId = request.CollapseId,
    };

    /// <remarks>
    /// The headers and the body are those of Apple's page "Starting and updating Live Activities with ActivityKit push
    /// notifications". It names no collapse id. A second start would show a second activity, so a start has one try.
    /// </remarks>
    private ApnsPush LiveActivity(PushRequest request, LiveActivityPush activity, ApnsKey key) => new()
    {
        Key = key,
        Environment = request.Environment,
        Token = request.Token,
        Topic = $"{request.AppId}.push-type.liveactivity",
        PushType = "liveactivity",
        // Apple counts only the pushes of the higher priority.
        Priority = activity.IsRepeat ? ApnsPriority.Normal : ApnsPriority.Immediate,
        Payload = LiveActivityPayload.Of(activity, time.GetUtcNow()),
        Expiration = Expiration(request),
        SendsOnce = activity.Event == LiveActivityEvents.Start,
    };

    private DateTimeOffset Expiration(PushRequest request) => request.LifetimeSeconds == 0
        ? DateTimeOffset.UnixEpoch
        : time.GetUtcNow().AddSeconds(request.LifetimeSeconds);

    private void Log(string caller, PushRequest request, ApnsResult result)
    {
        // A token that is no longer valid is part of every day. A 403 is about the key, and concerns every push.
        var level = result switch
        {
            { Outcome: ApnsOutcome.Accepted } => LogLevel.Debug,
            { Outcome: ApnsOutcome.Refused, Status: not 403 } => LogLevel.Information,
            { Outcome: ApnsOutcome.InvalidPush } => LogLevel.Information,
            _ => LogLevel.Warning,
        };
        log.Log(level, "{Kind} push of {Caller} for {AppId}: {Outcome} {Status} {Reason} {Detail}",
            request.Kind, caller, request.AppId, result.Outcome, result.Status, result.Reason, result.Detail);
    }

    private static IResult Answer(string outcome, ApnsResult result) => Results.Json(new PushAnswer(
        outcome,
        result.Status,
        result.Reason,
        result.TokenInvalidSince?.ToUnixTimeMilliseconds(),
        result.RetryAfter is { } wait ? WholeSeconds(wait) : null,
        result.ApnsId));

    private static long WholeSeconds(TimeSpan time) => (long)Math.Ceiling(time.TotalSeconds);

    private static IResult Invalid(string detail) =>
        Refuse(StatusCodes.Status400BadRequest, PushRefusals.InvalidRequest, detail);

    private static IResult NotConfigured() => Refuse(
        StatusCodes.Status503ServiceUnavailable, PushRefusals.NotConfigured, "the service has no key of Apple that it can use");

    private static IResult Refuse(int status, string code, string detail) =>
        Results.Json(new PushRefusal(code, detail), statusCode: status);
}
