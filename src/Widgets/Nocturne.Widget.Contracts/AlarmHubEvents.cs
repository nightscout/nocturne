using Nocturne.Core.Models;

namespace Nocturne.Widget.Contracts;

/// <summary>What an AlarmHub event means to a client: raise it (urgent or not) or clear it.</summary>
public readonly record struct AlarmEventKind(bool Urgent, bool Cleared)
{
    /// <summary>Whether an alarm of this kind carrying <paramref name="level"/> is urgent.</summary>
    public bool IsUrgent(int level) => Urgent || level >= AlarmHubEvents.UrgentLevel;
}

/// <summary>
/// The AlarmHub events a client listens for. The server sends the same notify payload under the engine
/// events as under the legacy ones.
/// </summary>
public static class AlarmHubEvents
{
    /// <summary>The notification level from which an alarm is urgent whatever its event name says.</summary>
    public const int UrgentLevel = 2;

    /// <summary>Each listened-for event and its kind.</summary>
    public static IReadOnlyDictionary<HubEvent, AlarmEventKind> Kinds { get; } =
        new Dictionary<HubEvent, AlarmEventKind>
        {
            [HubEvent.Alarm] = new(Urgent: false, Cleared: false),
            [HubEvent.UrgentAlarm] = new(Urgent: true, Cleared: false),
            [HubEvent.ClearAlarm] = new(Urgent: false, Cleared: true),
            [HubEvent.EngineAlarm] = new(Urgent: false, Cleared: false),
            [HubEvent.EngineUrgentAlarm] = new(Urgent: true, Cleared: false),
            [HubEvent.EngineClearAlarm] = new(Urgent: false, Cleared: true),
        };
}
