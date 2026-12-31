namespace Nocturne.Infrastructure.Apns;

public enum ApnsOutcome
{
    /// <summary>Apple took the push. It does not say whether the device got it.</summary>
    Accepted,

    /// <summary>Apple answered and did not take the push. The status and the reason say why.</summary>
    Refused,

    /// <summary>
    /// Apple did not answer two tries. It can still have taken the push, so a later try can show it again
    /// (<see cref="ApnsClient"/>).
    /// </summary>
    NoAnswer,

    /// <summary>The private key is not one that Apple gives out. Nothing was sent.</summary>
    UnreadableKey,

    /// <summary>The push cannot be put into a request, or names no environment of Apple. Nothing was sent.</summary>
    InvalidPush,
}

/// <summary>What became of a push. It never has the push token or anything of the key in it.</summary>
/// <param name="Status">Apple's HTTP status, when it answered.</param>
/// <param name="Reason">Apple's word for a refusal, such as <c>Unregistered</c>.</param>
/// <param name="TokenInvalidSince">
/// With a 410: when Apple knew that the push token was no longer valid. A token that the app
/// registered after that is a new registration, and still good.
/// </param>
/// <param name="RetryAfter">How long Apple asks to wait, when it says so.</param>
/// <param name="ApnsId">The id under which Apple knows the push.</param>
/// <param name="Detail">Why nothing was sent, or what each try without an answer met.</param>
public sealed record ApnsResult(
    ApnsOutcome Outcome,
    int? Status = null,
    string? Reason = null,
    DateTimeOffset? TokenInvalidSince = null,
    TimeSpan? RetryAfter = null,
    string? ApnsId = null,
    string? Detail = null);
