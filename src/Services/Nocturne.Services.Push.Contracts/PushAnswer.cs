using System.Text.Json.Serialization;

namespace Nocturne.Services.Push.Contracts;

/// <summary>
/// What became of a push that the service tried to send, always with HTTP status 200. With a
/// <see cref="PushRefusal"/> nothing went to Apple. Any other answer, such as a 502 of a proxy or a 500, can have
/// another body or none, and does not say what became of the push.
/// </summary>
/// <param name="Outcome">One of <see cref="PushOutcomes"/>.</param>
/// <param name="Status">Apple's HTTP status, when it answered.</param>
/// <param name="Reason">Apple's word for a refusal, such as <c>Unregistered</c>.</param>
/// <param name="TokenInvalidSinceMills">
/// With a 410: when Apple knew that the push token was no longer valid, in Unix milliseconds. A token that the app
/// registered after that is still good.
/// </param>
/// <param name="RetryAfterSeconds">How long Apple asks to wait, when it says so.</param>
/// <param name="ApnsId">The id under which Apple knows the push.</param>
public sealed record PushAnswer(
    [property: JsonPropertyName("outcome")] string Outcome,
    [property: JsonPropertyName("status")] int? Status = null,
    [property: JsonPropertyName("reason")] string? Reason = null,
    [property: JsonPropertyName("tokenInvalidSinceMills")] long? TokenInvalidSinceMills = null,
    [property: JsonPropertyName("retryAfterSeconds")] long? RetryAfterSeconds = null,
    [property: JsonPropertyName("apnsId")] string? ApnsId = null);

public static class PushOutcomes
{
    /// <summary>Apple took the push. It does not say whether the device got it.</summary>
    public const string Accepted = "accepted";

    /// <summary>Apple answered and did not take the push. The status and the reason say why.</summary>
    public const string Refused = "refused";

    /// <summary>Apple did not answer two tries. It can still have taken the push.</summary>
    public const string NoAnswer = "noAnswer";
}

/// <summary>Why the service sent nothing to Apple.</summary>
/// <param name="Code">One of <see cref="PushRefusals"/>.</param>
/// <param name="Detail">The same for a person. It never repeats a value from the request.</param>
public sealed record PushRefusal(
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("detail")] string Detail);

public static class PushRefusals
{
    /// <summary>401: the key is not one of a caller, or the service has no callers.</summary>
    public const string UnknownCaller = "unknownCaller";

    /// <summary>400: the request is not what <see cref="PushRequest"/> describes.</summary>
    public const string InvalidRequest = "invalidRequest";

    /// <summary>400: the service does not know this kind. A newer one can.</summary>
    public const string UnknownKind = "unknownKind";

    /// <summary>403: the service does not send for this app.</summary>
    public const string UnknownApp = "unknownApp";

    /// <summary>408: the body came too slowly. The same request can be sent again.</summary>
    public const string TooSlow = "tooSlow";

    /// <summary>413: the body is larger than any request.</summary>
    public const string TooLarge = "tooLarge";

    /// <summary>429: this caller, or all of them, sent too much. <c>Retry-After</c> says how long to wait.</summary>
    public const string TooManyRequests = "tooManyRequests";

    /// <summary>503: the operator has not given the service a key of Apple that it can use.</summary>
    public const string NotConfigured = "notConfigured";
}
