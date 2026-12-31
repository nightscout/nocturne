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

    /// <summary>What became of that start. Null when none was tried since the person turned the activity on.</summary>
    public LiveActivityAnswer? StartAnswer { get; init; }

    /// <summary>
    /// How many starts Apple took since the app last registered a token, with one whose sender stopped before it learned
    /// the answer. An app that shows a new activity registers its token, so nobody answered these.
    /// </summary>
    public int UnansweredStarts { get; init; }

    /// <summary>Whether the person swiped the activity away (<see cref="LiveActivityTiming.WasDismissed"/>) and did not open the app since.</summary>
    public bool Dismissed { get; init; }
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

    /// <summary>
    /// An activity that ended this close to <see cref="LongestRun"/> was ended by Apple. The app and the sender do not
    /// measure its start alike to the minute.
    /// </summary>
    public static readonly TimeSpan EndTolerance = TimeSpan.FromMinutes(15);

    /// <summary>The wait after the first start. It doubles with each one that nobody answers, up to <see cref="LongestBetweenStarts"/>.</summary>
    public static readonly TimeSpan BetweenStarts = TimeSpan.FromMinutes(30);

    public static readonly TimeSpan LongestBetweenStarts = TimeSpan.FromHours(4);

    /// <summary>How long an update that Apple took shows that the activity is still there.</summary>
    private static readonly TimeSpan SeenFor = TimeSpan.FromMinutes(1);

    /// <remarks>
    /// An activity past <see cref="LongestRun"/> gets more until there is an answer: it says since when the token is dead, and so
    /// whether the person swiped the activity away while nothing was sent.
    /// </remarks>
    public static bool SendsUpdate(LiveActivityState state, DateTimeOffset now)
    {
        if (state.StartedAt is null)
            return false;
        if (!IsRunning(state, now))
            return !WasAskedAfterEnd(state);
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
    /// <remarks>
    /// An activity that the sender knows of gets an update before, whose answer says when the person swiped it away. A
    /// sender asks for the update first. While the activity runs, only an update that
    /// Apple took will do. After that a refusal does too, so one that lasts does not stop the starts for good.
    /// </remarks>
    public static bool SendsStart(LiveActivityState state, DateTimeOffset now) =>
        state is { CanStart: true, Dismissed: false }
        && !(now < RenewsAt(state))
        && now - state.StartTriedAt >= WaitAfterStart(state.UnansweredStarts)
        && (state.StartedAt is null
            || (IsRunning(state, now)
                ? state.UpdateAnswer == LiveActivityAnswer.Taken && now - state.UpdatedAt < SeenFor
                : WasAskedAfterEnd(state)));

    /// <summary>
    /// Whether the person swiped the activity away, when Apple says that its token is dead since <paramref name="endedAt"/>.
    /// Apple gives the same answer for an activity that it ended itself, and for one that the app ended because a new one
    /// took its place.
    /// </summary>
    public static bool WasDismissed(LiveActivityState state, DateTimeOffset endedAt) =>
        endedAt < state.StartedAt + LongestRun - EndTolerance
        && state.UnansweredStarts == 0
        && !(state.StartAnswer == LiveActivityAnswer.None && state.StartTriedAt >= RenewsAt(state));

    private static TimeSpan WaitAfterStart(int unanswered)
    {
        var wait = BetweenStarts;
        for (var start = 1; start < unanswered && wait < LongestBetweenStarts; start++)
            wait *= 2;
        return TimeBounds.Shorter(wait, LongestBetweenStarts);
    }

    /// <summary>
    /// Whether an update tells the phone that its activity could not be renewed: there was no way to start a new one, the
    /// last try was not taken, or none came of the tries.
    /// </summary>
    public static bool RenewalFailed(LiveActivityState state, DateTimeOffset now) =>
        RenewsAt(state) is { } due && now >= due
        && (!state.CanStart
            || (state.StartTriedAt >= due && state.StartAnswer != LiveActivityAnswer.Taken)
            || now - due >= BetweenStarts);

    private static bool WasAskedAfterEnd(LiveActivityState state) => 
        state.UpdatedAt >= state.StartedAt + LongestRun && state.UpdateAnswer != LiveActivityAnswer.None;

    private static bool IsRunning(LiveActivityState state, DateTimeOffset now) => now - state.StartedAt < LongestRun;

    private static DateTimeOffset? RenewsAt(LiveActivityState state) => state.StartedAt + RenewAfter;
}
