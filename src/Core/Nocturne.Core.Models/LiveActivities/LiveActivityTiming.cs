namespace Nocturne.Core.Models.LiveActivities;

/// <summary>What became of a push to a Live Activity.</summary>
public enum LiveActivityAnswer
{
    /// <summary>Nobody knows whether it arrived, also when the sender stopped before it learned the answer.</summary>
    None = 0,

    /// <summary>Apple took it.</summary>
    Taken = 1,

    /// <summary>It was refused.</summary>
    Refused = 2,
}

/// <summary>What a sender knows about the Live Activity of one phone (<see cref="LiveActivityTiming"/>).</summary>
public sealed record LiveActivityState
{
    /// <summary>When the activity that the sender holds an update token of started. Null when it holds none.</summary>
    public DateTimeOffset? StartedAt { get; init; }

    /// <summary>Whether the content differs from that of the last update.</summary>
    public bool ContentChanged { get; init; }

    /// <summary>When the last update to this activity was sent. Null when none was.</summary>
    public DateTimeOffset? UpdatedAt { get; init; }

    public LiveActivityAnswer UpdateAnswer { get; init; }

    /// <summary>Whether the sender holds a token that starts an activity.</summary>
    public bool CanStart { get; init; }

    /// <summary>
    /// When a start was last tried. It is also the time when the person turned the activity on, since the app starts the
    /// first one itself.
    /// </summary>
    public DateTimeOffset StartTriedAt { get; init; }

    public LiveActivityAnswer StartAnswer { get; init; }
}

/// <summary>
/// When a Live Activity of a phone gets a push. It knows no content, app or sender: each one that sends to Live
/// Activities asks here, so that they all keep to one set of rules.
/// </summary>
public static class LiveActivityTiming
{
    /// <summary>The same content goes out again after this time, so that the phone sees that the server is still there.</summary>
    public static readonly TimeSpan RepeatAfter = TimeSpan.FromMinutes(5);

    public static readonly TimeSpan WaitAfterRefusal = TimeSpan.FromMinutes(5);

    /// <summary>Apple ends an activity after this time.</summary>
    public static readonly TimeSpan LongestRun = TimeSpan.FromHours(8);

    /// <summary>Leaves room for two tries before <see cref="LongestRun"/>.</summary>
    public static readonly TimeSpan RenewAfter = TimeSpan.FromHours(7);

    public static readonly TimeSpan BetweenStarts = TimeSpan.FromMinutes(30);

    public static bool SendsUpdate(LiveActivityState state, DateTimeOffset now)
    {
        if (!IsRunning(state, now))
            return false;
        if (state.UpdatedAt is not { } last)
            return true;

        return state.UpdateAnswer switch
        {
            LiveActivityAnswer.Refused => now - last >= WaitAfterRefusal,
            LiveActivityAnswer.None => true,
            _ => state.ContentChanged || now - last >= RepeatAfter,
        };
    }

    /// <summary>Whether to start a new activity, which takes the place of one that still runs.</summary>
    public static bool SendsStart(LiveActivityState state, DateTimeOffset now) =>
        state.CanStart && !(now < RenewsAt(state)) && now - state.StartTriedAt >= BetweenStarts;

    /// <summary>
    /// Whether an update tells the phone that its activity could not be renewed: there was no way to start a new one, the
    /// last try was not taken, or none came of the tries.
    /// </summary>
    public static bool RenewalFailed(LiveActivityState state, DateTimeOffset now) =>
        RenewsAt(state) is { } due && now >= due
        && (!state.CanStart
            || (state.StartTriedAt >= due && state.StartAnswer != LiveActivityAnswer.Taken)
            || now - due >= BetweenStarts);

    private static bool IsRunning(LiveActivityState state, DateTimeOffset now) => now - state.StartedAt < LongestRun;

    private static DateTimeOffset? RenewsAt(LiveActivityState state) => state.StartedAt + RenewAfter;
}
