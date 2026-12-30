namespace Nocturne.API.Services.AppPush;

/// <summary>
/// One push, which only asks an app to refresh a part of itself. It names no reading, site or person, so a sender has
/// none to pass on. A class and not a record, whose text would hold the token.
/// </summary>
public sealed class AppPush
{
    public required string Kind { get; init; }
    public required string Token { get; init; }
    public required string Environment { get; init; }
    public required string AppId { get; init; }

    /// <summary>How long Apple keeps the push for a phone that it cannot reach.</summary>
    public required TimeSpan Lifetime { get; init; }

    /// <summary>A push replaces an undelivered one with the same id. The same for each push of a kind, so it says nothing.</summary>
    public required string CollapseId { get; init; }
}

/// <summary>Carries pushes to Apple.</summary>
public interface IAppPushSender
{
    /// <summary>
    /// Whether this server sends pushes. Asked on every upload, so it answers from memory. While it is false, no upload
    /// asks for a push and no job runs.
    /// </summary>
    bool CanSend { get; }

    /// <summary>
    /// Until when nothing can be sent to <paramref name="environment"/>, because of a fault that concerns every push there.
    /// Null or past when there is none. A push that is claimed before then only loses its gap.
    /// </summary>
    DateTimeOffset? HeldUntil(string environment);

    /// <summary>
    /// Sends <paramref name="push"/> once. The caller has claimed it, and sends it again only after
    /// <see cref="AppPushOutcome.TooMany"/>.
    /// </summary>
    Task<AppPushResult> SendAsync(AppPush push, CancellationToken ct);
}

public enum AppPushOutcome
{
    /// <summary>Apple took the push.</summary>
    Sent,

    /// <summary>It was not sent, or nobody knows whether it was.</summary>
    Failed,

    /// <summary>The push service took no request for now, and nothing went to Apple.</summary>
    TooMany,

    /// <summary>Apple says that the token is not one of the app any more.</summary>
    DeadToken,
}

/// <param name="Outcome">What became of the push.</param>
/// <param name="DeadSince">With <see cref="AppPushOutcome.DeadToken"/>: since when, if Apple says so.</param>
/// <param name="Detail">Why the push was not sent, for the log. It holds nothing of the request.</param>
public sealed record AppPushResult(AppPushOutcome Outcome, DateTimeOffset? DeadSince = null, string? Detail = null);
