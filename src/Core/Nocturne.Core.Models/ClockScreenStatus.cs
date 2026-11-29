using System.Text.Json.Serialization;

namespace Nocturne.Core.Models;

/// <summary>What the screens showing a clock face last reported.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ClockScreenState>))]
public enum ClockScreenState
{
    /// <summary>No screen has opened the face.</summary>
    Never,

    /// <summary>A screen showed the face within <see cref="ClockScreenStatus.PresenceWindow"/>.</summary>
    On,

    /// <summary>A screen had the face open within the window, but hidden: another tab, a locked or sleeping display.</summary>
    Asleep,

    /// <summary>No screen has reported within the window; <see cref="ClockScreenStatus.LastSeenAt"/> says when one last did.</summary>
    Away,
}

/// <summary>
/// Whether a clock face is on a screen now, from the heartbeats its public view sends on its glucose poll.
/// </summary>
public class ClockScreenStatus
{
    /// <summary>
    /// The least time between two heartbeat writes to one column of one face, so a face open on
    /// several screens writes a row about once a minute rather than on every poll.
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
        var state = lastSeenAt switch
        {
            null => ClockScreenState.Never,
            _ when Within(lastVisibleAt, now) => ClockScreenState.On,
            _ when Within(lastSeenAt, now) => ClockScreenState.Asleep,
            _ => ClockScreenState.Away,
        };

        return new ClockScreenStatus { State = state, LastSeenAt = lastSeenAt };
    }

    private static bool Within(DateTime? at, DateTime now) => at is { } seen && now - seen <= PresenceWindow;
}
