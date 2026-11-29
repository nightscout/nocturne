using System.Text.Json.Serialization;

namespace Nocturne.Core.Models;

/// <summary>What the screens showing a clock face last reported.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ClockScreenState>))]
public enum ClockScreenState
{
    /// <summary>No screen has opened the face.</summary>
    Never,

    /// <summary>The newest heartbeat, within <see cref="ClockScreenStatus.PresenceWindow"/>, came from a page that was showing.</summary>
    On,

    /// <summary>The newest heartbeat, within the window, came from a page that was open but hidden: another tab, or a browser in the background.</summary>
    Asleep,

    /// <summary>No screen has reported within the window; <see cref="ClockScreenStatus.LastSeenAt"/> says when one last did.</summary>
    Away,
}

/// <summary>
/// Whether a clock face is on a screen now, from the heartbeats its public view sends on its glucose poll.
/// </summary>
/// <remarks>
/// The face keeps two times: the newest heartbeat of any kind, and the newest from a showing page. A
/// written visible heartbeat sets both, so the face reads as on exactly while the visible time is the
/// newest. A heartbeat that changes the state skips the throttle (<see cref="HeartbeatDue"/>), so a page
/// that goes hidden reads as asleep on its next poll rather than after the window. With no screen
/// identity, two screens in different states make the status follow whichever polled last (#4631).
/// </remarks>
public class ClockScreenStatus
{
    /// <summary>
    /// The least time between two heartbeats written in the same state, so a face open on several
    /// screens writes a row about once a minute rather than on every poll.
    /// </summary>
    public static readonly TimeSpan HeartbeatInterval = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How old the newest heartbeat may be for a screen to count as present. A hidden tab's timers
    /// are throttled to about once a minute, and <see cref="HeartbeatInterval"/> can skip one more
    /// poll, so an open screen's heartbeat can be close to two minutes old.
    /// </summary>
    public static readonly TimeSpan PresenceWindow = TimeSpan.FromMinutes(3);

    /// <summary>
    /// How old the newest heartbeat must be before a change of state skips <see cref="HeartbeatInterval"/>.
    /// Anyone holding the link can alternate the visibility it sends, so this caps a face at about six
    /// writes a minute; a real screen polls 30 seconds apart, so its change still shows at once.
    /// </summary>
    public static readonly TimeSpan StateChangeFloor = TimeSpan.FromSeconds(10);

    public ClockScreenState State { get; set; }

    /// <summary>The newest heartbeat from any screen, visible or not; null when none has opened the face.</summary>
    public DateTime? LastSeenAt { get; set; }

    /// <param name="lastSeenAt">The newest heartbeat.</param>
    /// <param name="lastVisibleAt">The newest heartbeat from a page the screen was showing.</param>
    /// <param name="now">The time the status is read at.</param>
    public static ClockScreenStatus At(DateTime? lastSeenAt, DateTime? lastVisibleAt, DateTime now)
    {
        var newest = Later(lastSeenAt, lastVisibleAt);
        var state = newest switch
        {
            null => ClockScreenState.Never,
            _ when lastVisibleAt == newest && Within(lastVisibleAt, now) => ClockScreenState.On,
            _ when Within(newest, now) => ClockScreenState.Asleep,
            _ => ClockScreenState.Away,
        };

        return new ClockScreenStatus { State = state, LastSeenAt = newest };
    }

    /// <summary>
    /// Whether a heartbeat would change what the face holds: one in the same state as the newest
    /// once that state's time is older than <see cref="HeartbeatInterval"/>, or one in a new state
    /// (visible after hidden, or hidden after visible) once the newest heartbeat is at least
    /// <see cref="StateChangeFloor"/> old. The write's WHERE repeats these clauses term for term, so
    /// they hold across replicas and a poll that races another writes nothing twice.
    /// </summary>
    public static bool HeartbeatDue(DateTime? lastSeenAt, DateTime? lastVisibleAt, bool visible, DateTime now)
    {
        var stale = now - HeartbeatInterval;
        var settled = now - StateChangeFloor;
        var newestWasVisible = lastVisibleAt >= lastSeenAt;
        var newestWasHidden = lastVisibleAt is null || lastVisibleAt < lastSeenAt;
        return lastSeenAt is null || (visible
            ? (newestWasVisible && lastVisibleAt < stale) || (newestWasHidden && lastSeenAt <= settled)
            : (newestWasHidden && lastSeenAt < stale) || (newestWasVisible && lastVisibleAt <= settled));
    }

    private static DateTime? Later(DateTime? a, DateTime? b) => a > b || b is null ? a : b;

    private static bool Within(DateTime? at, DateTime now) => at is { } seen && now - seen <= PresenceWindow;
}
