using Nocturne.Core.Models;

namespace Nocturne.API.Services.Notifications;

/// <summary>What a bridge asks of the v2 alarms of its tenant (<see cref="OverlayAlarmState"/>).</summary>
/// <param name="Cleared">Whether the last event the web overlay was sent is an all-clear; false when none is known.</param>
/// <param name="Sounding">The alarms still sounding, the most severe last, and of one level the newest last.</param>
public sealed record OverlayAlarms(bool Cleared, IReadOnlyList<NotificationBase> Sounding);

/// <summary>
/// The v2 alarms each tenant's alarm clients and web overlay were sent, for a page or a bridge that had no
/// connection when one was raised or cleared. A client empties itself at any all-clear, whatever its group and
/// level; an alarm sounds on here until an all-clear or an ack covers it (<see cref="Covers"/>), since the client
/// may never have heard it. One per instance and in memory, so after a restart nothing is known until the next event.
/// </summary>
public sealed class OverlayAlarmState
{
    internal const int MaxSoundingPerTenant = 100;
    internal const int MaxTextLength = 2000;

    private sealed class Alarms
    {
        public bool Cleared;
        public readonly List<NotificationBase> Sounding = [];
    }

    private readonly Dictionary<Guid, Alarms> _tenants = [];
    private readonly Lock _gate = new();

    /// <summary>
    /// Records <paramref name="alarm"/> in place of an earlier one of its group and level, and gives it a
    /// <see cref="NotificationBase.RaiseId"/> of its own. A tenant at its cap gives up the oldest.
    /// </summary>
    public void Raised(Guid tenantId, NotificationBase alarm)
    {
        alarm.RaiseId = Guid.CreateVersion7();
        lock (_gate)
        {
            if (!_tenants.TryGetValue(tenantId, out var alarms))
                _tenants[tenantId] = alarms = new Alarms();

            alarms.Cleared = false;
            alarms.Sounding.RemoveAll(a => a.Level == alarm.Level && Group(a.Group) == Group(alarm.Group));
            if (alarms.Sounding.Count >= MaxSoundingPerTenant)
                alarms.Sounding.RemoveAt(0);
            alarms.Sounding.Add(Kept(alarm));
        }
    }

    /// <summary>Records an all-clear, which an ack sends too, with the group and level it was given for.</summary>
    public void Cleared(Guid tenantId, NotificationBase clear)
    {
        lock (_gate)
        {
            if (!_tenants.TryGetValue(tenantId, out var alarms))
                _tenants[tenantId] = alarms = new Alarms();

            alarms.Cleared = true;
            alarms.Sounding.RemoveAll(a => Covers(clear.Group, clear.Level, a.Group, a.Level));
        }
    }

    /// <summary>What is kept of <paramref name="alarm"/>, bounded, since the caller chose its size.</summary>
    private static NotificationBase Kept(NotificationBase alarm) => new()
    {
        Level = alarm.Level,
        Title = ColumnText.Fit(alarm.Title, MaxTextLength),
        Message = ColumnText.Fit(alarm.Message, MaxTextLength),
        Group = Group(alarm.Group),
        Timestamp = alarm.Timestamp,
        Plugin = alarm.Plugin is null ? null : ColumnText.Fit(alarm.Plugin, MaxTextLength),
        EventName = alarm.EventName is null ? null : ColumnText.Fit(alarm.EventName, MaxTextLength),
        Count = alarm.Count,
        LastRecorded = alarm.LastRecorded,
        Persistent = alarm.Persistent,
        RaiseId = alarm.RaiseId,
    };

    public OverlayAlarms Current(Guid tenantId)
    {
        lock (_gate)
        {
            return _tenants.TryGetValue(tenantId, out var alarms)
                ? new OverlayAlarms(alarms.Cleared, [.. alarms.Sounding.OrderBy(a => a.Level)])
                : new OverlayAlarms(Cleared: false, []);
        }
    }

    /// <summary>
    /// Whether an all-clear of <paramref name="clearGroup"/> ends an alarm: one of that group at
    /// <paramref name="clearLevel"/> and below, or at every level when it names none.
    /// </summary>
    internal static bool Covers(string clearGroup, int clearLevel, string group, int level) =>
        Group(group) == Group(clearGroup) && (clearLevel <= 0 || level <= clearLevel);

    private static string Group(string group) => LegacyAlarmSnoozeStore.GroupKey(group);
}
