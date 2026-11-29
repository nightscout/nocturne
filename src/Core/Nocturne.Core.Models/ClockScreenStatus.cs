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
/// newest. A heartbeat that changes the state is written at once (<see cref="HeartbeatDue"/>), so a page
/// that goes hidden reads as asleep on its next poll rather than after the window. With no screen
/// identity, two screens in different states make the status follow whichever polled last.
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
    /// Whether a heartbeat would change what the face holds: a heartbeat in a new state (visible after
    /// hidden, or hidden after visible), or one in the same state once its time is older than
    /// <see cref="HeartbeatInterval"/>. The write repeats this test in its own statement, so a poll
    /// that races another writes nothing twice.
    /// </summary>
    public static bool HeartbeatDue(DateTime? lastSeenAt, DateTime? lastVisibleAt, bool visible, DateTime now)
    {
        var stale = now - HeartbeatInterval;
        return visible
            ? lastVisibleAt is not { } shown || shown < stale || shown < lastSeenAt
            : lastSeenAt is not { } seen || seen < stale || lastVisibleAt >= seen;
    }

    private static DateTime? Later(DateTime? a, DateTime? b) => a > b || b is null ? a : b;

    private static bool Within(DateTime? at, DateTime now) => at is { } seen && now - seen <= PresenceWindow;
}
