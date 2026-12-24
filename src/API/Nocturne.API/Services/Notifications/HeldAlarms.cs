using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Realtime;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Notifications;

/// <summary>
/// The v2 alarms raised while an ack silenced their level and group (<see cref="LegacyAlarmSnoozeStore"/>): the
/// newest of each level and group is sent when the silence ends, unless an all-clear came first.
/// </summary>
/// <remarks>
/// NIGHTSCOUT-COMPAT: Nightscout drops such an alarm and relies on its plugins, which raise theirs again on every
/// data load. Here a script raises an alarm once, so a dropped one would never sound. Held in memory as the
/// silence itself is, so a restart ends the silence and loses the alarm.
/// </remarks>
public sealed class HeldAlarms(
    LegacyAlarmSnoozeStore snoozes, IServiceScopeFactory scopes, TimeProvider time, ILogger<HeldAlarms> logger)
{
    internal const string AuditEndpoint = "service:held-alarms";

    private readonly Dictionary<(Guid TenantId, string Group, int Level), NotificationBase> _held = [];
    private readonly Lock _gate = new();

    /// <summary>
    /// Holds <paramref name="alarm"/> and returns when it is sent, or null when nothing silences it: the caller
    /// sends it, and it replaces one still held.
    /// </summary>
    public DateTimeOffset? TryHold(TenantContext tenant, NotificationBase alarm)
    {
        var key = (tenant.TenantId, Group(alarm.Group), alarm.Level);
        DateTimeOffset until;
        lock (_gate)
        {
            if (snoozes.SnoozedUntil(tenant.TenantId, alarm.Level, alarm.Group) is not { } silenced)
            {
                _held.Remove(key);
                return null;
            }

            until = silenced;
            var waiting = _held.ContainsKey(key);
            _held[key] = alarm;
            if (waiting)
                return until;
        }

        _ = SendAtEndAsync(tenant, key, until);
        return until;
    }

    /// <summary>
    /// Drops what is held of <paramref name="group"/> at <paramref name="level"/> and below, or at every level for
    /// an all-clear that names none.
    /// </summary>
    public void Drop(Guid tenantId, string group, int level)
    {
        lock (_gate)
        {
            foreach (var key in _held.Keys.Where(k =>
                         k.TenantId == tenantId && k.Group == Group(group) && (level <= 0 || k.Level <= level)).ToList())
                _held.Remove(key);
        }
    }

    private static string Group(string group) => ColumnText.Fit(group, LegacyAlarmSnoozeStore.MaxGroupLength);

    private async Task SendAtEndAsync(TenantContext tenant, (Guid TenantId, string Group, int Level) key, DateTimeOffset until)
    {
        try
        {
            NotificationBase? alarm = null;
            for (DateTimeOffset? end = until; end is { } at;)
            {
                var wait = at - time.GetUtcNow();
                if (wait > TimeSpan.Zero)
                    await Task.Delay(wait, time);
                lock (_gate)
                {
                    // An ack as the silence ended starts another, which holds the alarm on.
                    end = snoozes.SnoozedUntil(key.TenantId, key.Level, key.Group);
                    if (end is null && !_held.Remove(key, out alarm))
                        return;
                }
            }

            await using var scope = TenantJobScope.Open(scopes, tenant, AuditEndpoint);
            await SendAsync(scope.ServiceProvider.GetRequiredService<ISignalRBroadcastService>(), alarm!);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, CancellationToken.None))
        {
            logger.LogError(ex, "Could not send the held level {Level} alarm of tenant {TenantId}", key.Level, key.TenantId);
        }
    }

    /// <summary>Sends an alarm of level 1 or 2 to alarm clients.</summary>
    internal static Task SendAsync(ISignalRBroadcastService broadcast, NotificationBase alarm) =>
        alarm.Level == 2 ? broadcast.BroadcastUrgentAlarmAsync(alarm) : broadcast.BroadcastAlarmAsync(alarm);
}
