using Nocturne.API.Services.Alerts;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Notifications;

/// <summary>
/// Nightscout's alarm table for the alarms raised through v2 notifications: until when each tenant's alarm of a
/// level and group is snoozed. One per instance, because <see cref="NotificationV1Service"/> lives for one
/// request and a snooze must outlast it. A snooze lasts at most <see cref="AlarmAckHandler.MaxSilence"/>, a
/// tenant holds at most <see cref="MaxAlarmsPerTenant"/>, and a group is cut to <see cref="MaxGroupLength"/>
/// characters, so a caller that only holds the right to snooze cannot grow the table without bound.
/// </summary>
public sealed class LegacyAlarmSnoozeStore(TimeProvider timeProvider)
{
    internal const int MaxAlarmsPerTenant = 100;
    internal const int MaxGroupLength = 128;

    private readonly Dictionary<(Guid TenantId, int Level, string Group), DateTimeOffset> _snoozedUntil = [];
    private readonly Lock _gate = new();

    /// <summary>
    /// Snoozes the alarm for <paramref name="silenceTimeMs"/>, unless an earlier snooze of it has not
    /// ended. Returns false in that case, and the earlier snooze stands. A tenant at its cap gives up
    /// the snooze that ends first.
    /// </summary>
    /// <param name="tenantId">The tenant of the alarm.</param>
    /// <param name="level">The level of the alarm.</param>
    /// <param name="group">The group of the alarm.</param>
    /// <param name="silenceTimeMs">How long, in milliseconds.</param>
    /// <param name="from">
    /// The start, now when null. An ack that silences two levels gives both the same one, so that they end together
    /// (<see cref="HeldAlarms"/>).
    /// </param>
    public bool TrySnooze(Guid tenantId, int level, string group, int silenceTimeMs, DateTimeOffset? from = null)
    {
        var now = from ?? timeProvider.GetUtcNow();
        var key = Key(tenantId, level, group);
        var silence = TimeSpan.FromMilliseconds(Math.Clamp(silenceTimeMs, 0, AlarmAckHandler.MaxSilence.TotalMilliseconds));

        lock (_gate)
        {
            if (_snoozedUntil.TryGetValue(key, out var until) && now < until)
                return false;

            if (!_snoozedUntil.ContainsKey(key))
                MakeRoom(tenantId, now);

            _snoozedUntil[key] = now + silence;
            return true;
        }
    }

    /// <summary>When the snooze of the alarm ends, or null when none holds it now.</summary>
    public DateTimeOffset? SnoozedUntil(Guid tenantId, int level, string group)
    {
        lock (_gate)
        {
            return _snoozedUntil.TryGetValue(Key(tenantId, level, group), out var until) && timeProvider.GetUtcNow() < until
                ? until
                : null;
        }
    }

    private static (Guid TenantId, int Level, string Group) Key(Guid tenantId, int level, string group) =>
        (tenantId, level, GroupKey(group));

    /// <summary>A group as the stores of v2 alarms compare it.</summary>
    internal static string GroupKey(string group) => ColumnText.Fit(group, MaxGroupLength);

    private void MakeRoom(Guid tenantId, DateTimeOffset now)
    {
        var held = _snoozedUntil.Where(e => e.Key.TenantId == tenantId).ToList();
        foreach (var (key, until) in held)
        {
            if (until <= now)
                _snoozedUntil.Remove(key);
        }

        held.RemoveAll(e => e.Value <= now);
        if (held.Count < MaxAlarmsPerTenant)
            return;

        _snoozedUntil.Remove(held.MinBy(e => e.Value).Key);
    }
}
