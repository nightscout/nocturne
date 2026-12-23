using System.Text.Json.Serialization;

namespace Nocturne.Core.Models;

/// <summary>What the screens showing a clock face last reported.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ClockScreenState>))]
public enum ClockScreenState
{
    /// <summary>No screen has opened the face.</summary>
    Never,

    /// <summary>A screen's latest heartbeat, within <see cref="ClockScreenStatus.PresenceWindow"/>, came from a page that was showing.</summary>
    On,

    /// <summary>Screens reported within the window, and each one's page was open but hidden: another tab, or a browser in the background.</summary>
    Asleep,

    /// <summary>No screen has reported within the window; <see cref="ClockScreenStatus.LastSeenAt"/> says when one last did.</summary>
    Away,
}

/// <summary>The latest heartbeat of one screen showing a clock face.</summary>
/// <param name="Screen">
/// The random id the page made for itself, which tells two screens on one link apart and grants
/// nothing. Pages that send none, as those opened before screens sent one, count as one screen.
/// </param>
/// <param name="At">When it was recorded.</param>
/// <param name="Visible">Whether the page was showing on its screen.</param>
public sealed record ClockScreenHeartbeat(
    [property: JsonPropertyName("id")] Guid? Screen,
    [property: JsonPropertyName("at")] DateTime At,
    [property: JsonPropertyName("on")] bool Visible);

/// <summary>
/// Whether a clock face is on a screen now, from the heartbeats its public view sends on its glucose poll.
/// </summary>
/// <remarks>
/// The face keeps the latest heartbeat of each screen (<see cref="Record"/>), so a hidden tab on one
/// device does not hide that another device shows the face.
/// </remarks>
public class ClockScreenStatus
{
    /// <summary>
    /// The least time between two heartbeats one screen writes in the same state. Under
    /// <see cref="WriteFloor"/> only the first of several screens that poll together is written, so it
    /// must then stay quiet long enough for the next polls to record the others. Just under two
    /// minutes, so a hidden page, which polls about once a minute, writes at two and not at three.
    /// </summary>
    public static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(110);

    /// <summary>
    /// How old a heartbeat may be for its screen to count as present. A hidden tab's timers are
    /// throttled to about once a minute, so its heartbeat can be close to three minutes old when
    /// <see cref="HeartbeatInterval"/> just skipped one, or more when another screen wrote first.
    /// </summary>
    public static readonly TimeSpan PresenceWindow = TimeSpan.FromMinutes(4);

    /// <summary>
    /// The least time between two writes to a face, whichever screens they are from. Anyone holding the
    /// link can alternate the visibility and the screen id it sends, so this caps a face at about six
    /// writes a minute.
    /// </summary>
    public static readonly TimeSpan WriteFloor = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The most screens a face keeps, so a link holder cannot grow the row. With more, too few of them
    /// would get a write within <see cref="PresenceWindow"/> under <see cref="WriteFloor"/>.
    /// </summary>
    public const int MaxScreens = 6;

    public ClockScreenState State { get; set; }

    /// <summary>How many screens show the face now.</summary>
    public int ScreensOn { get; set; }

    /// <summary>The newest heartbeat from any screen, visible or not; null when none has opened the face.</summary>
    public DateTime? LastSeenAt { get; set; }

    /// <param name="lastSeenAt">The newest heartbeat of any screen.</param>
    /// <param name="screens">The latest heartbeat of each screen.</param>
    /// <param name="now">The time the status is read at.</param>
    public static ClockScreenStatus At(DateTime? lastSeenAt, IReadOnlyList<ClockScreenHeartbeat> screens, DateTime now)
    {
        var present = Present(screens, now).ToList();
        var on = present.Count(s => s.Visible);
        return new ClockScreenStatus
        {
            State = lastSeenAt is null ? ClockScreenState.Never
                : on > 0 ? ClockScreenState.On
                : present.Count > 0 ? ClockScreenState.Asleep
                : ClockScreenState.Away,
            ScreensOn = on,
            LastSeenAt = lastSeenAt,
        };
    }

    /// <summary>
    /// The heartbeats the face keeps once <paramref name="beat"/> is recorded, or null when it is not to
    /// be written: its screen reported the same state within <see cref="HeartbeatInterval"/>, any screen
    /// wrote within <see cref="WriteFloor"/>, or <see cref="MaxScreens"/> others rank above it. Screens
    /// past the window go, and of the rest a showing one ranks above a hidden one, then the newest.
    /// </summary>
    public static IReadOnlyList<ClockScreenHeartbeat>? Record(
        DateTime? lastSeenAt, IReadOnlyList<ClockScreenHeartbeat> screens, ClockScreenHeartbeat beat)
    {
        if (lastSeenAt > beat.At - WriteFloor)
            return null;

        var known = screens.FirstOrDefault(s => s.Screen == beat.Screen);
        if (known is not null && known.Visible == beat.Visible && known.At >= beat.At - HeartbeatInterval)
            return null;

        var kept = Present(screens, beat.At)
            .Where(s => s.Screen != beat.Screen)
            .Append(beat)
            .OrderByDescending(s => s.Visible)
            .ThenByDescending(s => s.At)
            .Take(MaxScreens)
            .ToList();
        return kept.Contains(beat) ? kept : null;
    }

    private static IEnumerable<ClockScreenHeartbeat> Present(IEnumerable<ClockScreenHeartbeat> screens, DateTime now) =>
        screens.Where(s => now - s.At <= PresenceWindow);
}
