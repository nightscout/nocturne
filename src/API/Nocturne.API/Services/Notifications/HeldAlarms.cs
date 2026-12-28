using Nocturne.API.Helpers;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Realtime;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Notifications;

/// <summary>
/// The v2 alarms raised while an ack silenced their level and group (<see cref="LegacyAlarmSnoozeStore"/>): the
/// newest of each level and group is sent when the silence ends, unless an all-clear came first. Where both levels
/// of a group are due, only the urgent one is sent, as Nightscout sends the highest alarm of a group.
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

    /// <summary>The keys with a timer running, so that an alarm raised again after an all-clear starts no second one.</summary>
    private readonly HashSet<(Guid TenantId, string Group, int Level)> _timed = [];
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
            _held[key] = alarm;
            if (!_timed.Add(key))
                return until;
        }

        _ = ExecutionFlow.WithoutFlow(() => SendAtEndAsync(tenant, key, until));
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
                    if (end is not null)
                        continue;
                    _timed.Remove(key);
                    if (!_held.Remove(key, out alarm) || OutrankedNow(key))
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

    /// <summary>
    /// Whether an urgent alarm of the group is due now too, so that the warning is not sent. An urgent one takes the
    /// warning that is due with it, whichever timer runs first.
    /// </summary>
    private bool OutrankedNow((Guid TenantId, string Group, int Level) key)
    {
        var other = key with { Level = key.Level == 2 ? 1 : 2 };
        if (!_held.ContainsKey(other) || snoozes.SnoozedUntil(other.TenantId, other.Level, other.Group) is not null)
            return false;
        if (key.Level != 2)
            return true;
        _held.Remove(other);
        return false;
    }

    /// <summary>Sends an alarm of level 1 or 2 to alarm clients.</summary>
    internal static Task SendAsync(ISignalRBroadcastService broadcast, NotificationBase alarm) =>
        alarm.Level == 2 ? broadcast.BroadcastUrgentAlarmAsync(alarm) : broadcast.BroadcastAlarmAsync(alarm);
}
