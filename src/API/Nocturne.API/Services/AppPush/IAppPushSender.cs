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
    /// Sends <paramref name="push"/> once. The caller has claimed it and never sends it again, also when this throws.
    /// </summary>
    Task SendAsync(AppPush push, CancellationToken ct);
}

/// <summary>The sender of a server that no push service is set up for.</summary>
internal sealed class NoAppPushSender : IAppPushSender
{
    public bool CanSend => false;

    public Task SendAsync(AppPush push, CancellationToken ct) => Task.CompletedTask;
}
