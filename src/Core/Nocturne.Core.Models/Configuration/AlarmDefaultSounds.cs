namespace Nocturne.Core.Models.Configuration;

/// <summary>
/// The built-in sound an alarm of an urgency plays when its profile names none. The web holds a copy for an
/// alarm with no answer from the server, which <c>AlarmDefaultMirrorTests</c> holds to this table.
/// </summary>
public static class AlarmDefaultSounds
{
    public static string For(AlarmUrgency urgency) =>
        urgency switch
        {
            AlarmUrgency.Urgent => "alarm-urgent",
            AlarmUrgency.Warning => "alarm-default",
            _ => throw new ArgumentOutOfRangeException(nameof(urgency), urgency, null),
        };
}
