using System.Globalization;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.Alerts.Conditions;
using Nocturne.API.Services.Identity;
using Nocturne.API.Services.Realtime;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Models.Widget;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// The AlarmHub events that carry the alert engine's alarms. They are not the legacy <c>alarm</c>,
/// <c>urgent_alarm</c> and <c>clear_alarm</c>, so the bridge relays them to the Socket.IO
/// <c>/alarm</c> namespace alone: the web app shows engine alerts as in-app notifications and keeps
/// its alarm overlay for alarms raised through v2 notifications.
/// </summary>
public static class EngineAlarmEvents
{
    public const string Alarm = "engine_alarm";
    public const string UrgentAlarm = "engine_urgent_alarm";
    public const string ClearAlarm = "engine_clear_alarm";
}

/// <summary>An engine alarm as AlarmHub sends it: one of the <see cref="EngineAlarmEvents"/> and its Nightscout notify.</summary>
public sealed record EngineAlarm(string EventName, NotificationBase Notify);

/// <summary>A sounding excursion and the Nightscout level its alarm has: 2 for a critical rule, 1 for a warning.</summary>
public sealed record SoundingAlarm(Guid ExcursionId, int Level);

/// <summary>
/// The alert engine on the Nightscout <c>/alarm</c> namespace: raises a dispatched excursion as an
/// alarm, sends the all-clear, and names the alarm a new subscriber should hear.
/// </summary>
/// <remarks>
/// Every <c>clear_alarm</c> consumer (AAPS, the Nocturne web store) dismisses every alarm it holds, and
/// the engine raises an excursion once rather than on every reading. So the all-clear goes out only
/// when nothing is still alarming: an open, unacknowledged, unsnoozed, unsuppressed excursion of a
/// warning or critical rule. A member's mute is theirs alone and does not quiet the tenant's alarm.
/// </remarks>
public interface IEngineAlarmRelay
{
    /// <summary>Raises a dispatched excursion to alarm subscribers. An info rule raises nothing.</summary>
    Task RaiseAsync(AlertPayload payload, CancellationToken ct);

    /// <summary>
    /// Sends the all-clear after a change to <paramref name="changedExcursionIds"/>, when one of them
    /// is a real excursion of a warning or critical rule and nothing is still alarming.
    /// </summary>
    Task ClearIfQuietAsync(IReadOnlyCollection<Guid> changedExcursionIds, CancellationToken ct);

    /// <summary>Every excursion still alarming, the most severe first.</summary>
    Task<IReadOnlyList<SoundingAlarm>> SoundingAsync(CancellationToken ct);

    /// <summary>The alarm of the most severe, most recent excursion still alarming, or null.</summary>
    Task<EngineAlarm?> HighestAlarmingAsync(CancellationToken ct);

    /// <summary>
    /// The open alarm of a warning or critical rule that a display shows <paramref name="subjectId"/>, or
    /// null: one that sounds before one that does not, then the most severe, then the newest. An
    /// acknowledged, snoozed or suppressed alarm is given as silenced, and so is one this subject muted.
    /// </summary>
    /// <param name="subjectId">Whose mutes apply; null when the caller has no account.</param>
    Task<V4AlarmState?> DisplayedAlarmAsync(Guid? subjectId, CancellationToken ct);
}

internal sealed class EngineAlarmRelay(
    INocturneDbContextFactory contextFactory,
    ITenantAccessor tenantAccessor,
    ITenantGlucoseUnits glucoseUnits,
    ICanonicalGlucoseService canonicalGlucose,
    ISignalRBroadcastService broadcastService,
    TimeProvider timeProvider,
    ILogger<EngineAlarmRelay> logger)
    : IEngineAlarmRelay
{
    /// <remarks>
    /// A notice that a rule cannot be evaluated (<see cref="AlertPayloadKind.Unevaluable"/>) is not
    /// raised: every <c>/alarm</c> client (AAPS, the web overlay) would sound it as a glucose alarm.
    /// Its excursion has no null end, so it is never alarming, and the all-clear reads only
    /// excursions of a condition.
    /// </remarks>
    public async Task RaiseAsync(AlertPayload payload, CancellationToken ct)
    {
        if (payload.Kind != AlertPayloadKind.Excursion || !RaisesAlarm(payload.Severity)) return;

        try
        {
            var useMmol = payload.GlucoseValue is not null && await glucoseUnits.UsesMmolAsync(ct);
            var alarm = Map(payload, useMmol, timeProvider.GetUtcNow())!;
            await broadcastService.BroadcastEngineAlarmAsync(alarm.EventName, alarm.Notify);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            logger.LogError(ex, "Failed to raise the alarm for excursion {ExcursionId}", payload.ExcursionId);
        }
    }

    public async Task ClearIfQuietAsync(IReadOnlyCollection<Guid> changedExcursionIds, CancellationToken ct)
    {
        if (changedExcursionIds.Count == 0) return;

        try
        {
            await using var db = await contextFactory.CreateAsync(ct);

            var raisedAnAlarm = await db.AlertInstances
                .AsNoTracking()
                .OfCondition()
                .Where(i => changedExcursionIds.Contains(i.AlertExcursionId))
                .AnyAsync(RaisesAlarmByRule, ct);
            if (!raisedAnAlarm) return;

            if (await Alarming(db, timeProvider.GetUtcNow().UtcDateTime).AnyAsync(ct)) return;

            await broadcastService.BroadcastEngineAlarmAsync(EngineAlarmEvents.ClearAlarm, new NotificationBase
            {
                Clear = true,
                Title = "All Clear",
                Timestamp = timeProvider.GetUtcNow().ToUnixTimeMilliseconds(),
            });
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            logger.LogError(ex, "Failed to decide the all-clear after excursions {ExcursionIds} changed",
                string.Join(",", changedExcursionIds));
        }
    }

    public async Task<IReadOnlyList<SoundingAlarm>> SoundingAsync(CancellationToken ct)
    {
        await using var db = await contextFactory.CreateAsync(ct);
        var sounding = await Alarming(db, timeProvider.GetUtcNow().UtcDateTime)
            .Select(i => new { i.AlertExcursionId, i.AlertExcursion!.AlertRule!.Severity })
            .Distinct()
            .ToListAsync(ct);
        return [.. sounding
            .Select(s => new SoundingAlarm(s.AlertExcursionId, LevelOf(s.Severity)))
            .OrderByDescending(s => s.Level)];
    }

    public async Task<EngineAlarm?> HighestAlarmingAsync(CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow();

        AlarmingExcursion? top;
        await using (var db = await contextFactory.CreateAsync(ct))
        {
            top = await Alarming(db, now.UtcDateTime)
                .OrderByDescending(AlertRuleMapper.SeverityReadsAs(RuleSeverity, AlertRuleSeverity.Critical))
                .ThenByDescending(i => i.TriggeredAt)
                .Select(i => new AlarmingExcursion(
                    i.Id,
                    i.AlertExcursionId,
                    i.AlertExcursion!.AlertRule!.Name,
                    i.AlertExcursion.AlertRule.ConditionType,
                    i.AlertExcursion.AlertRule.ScopeClass,
                    i.AlertExcursion.AlertRule.Severity))
                .FirstOrDefaultAsync(ct);
        }
        if (top is null) return null;

        var fresh = AlertReadings.Fresh(
            (await AlertReadings.SelectAsync(canonicalGlucose, now.UtcDateTime, ct)).Selected, now.UtcDateTime);

        var payload = new AlertPayload
        {
            AlertType = AlertRuleMapper.Readable(top.ConditionType),
            ScopeClass = AlertRuleMapper.Readable(top.ScopeClass),
            RuleName = top.RuleName,
            GlucoseValue = fresh?.Mgdl.ToDecimal(),
            OutsideSensorRange = fresh?.OutsideSensorRange,
            Trend = null,
            TrendRate = null,
            ReadingTimestamp = fresh?.Timestamp ?? now.UtcDateTime,
            ExcursionId = top.ExcursionId,
            InstanceId = top.InstanceId,
            TenantId = tenantAccessor.TenantId,
            SubjectName = string.Empty,
            ActiveExcursionCount = 0,
            Severity = AlertRuleMapper.Readable(top.Severity),
        };
        return Map(payload, fresh is not null && await glucoseUnits.UsesMmolAsync(ct), now);
    }

    public async Task<V4AlarmState?> DisplayedAlarmAsync(Guid? subjectId, CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        await using var db = await contextFactory.CreateAsync(ct);

        var open = await db.AlertExcursions
            .AsNoTracking()
            .Include(e => e.AlertRule)
            .Include(e => e.Instances)
            .OfCondition()
            .Where(e => e.EndedAt == null && e.Instances.Any(i => i.ResolvedAt == null))
            .Where(AlertRuleMapper.SeverityReadsAs<AlertExcursionEntity>(e => e.AlertRule!.Severity, AlarmSeverities))
            .ToListAsync(ct);
        if (open.Count == 0) return null;

        var openIds = open.Select(e => e.Id).ToList();
        var muted = subjectId is { } subject
            ? await db.AlertExcursionMutes
                .AsNoTracking()
                .Where(m => m.SubjectId == subject && openIds.Contains(m.AlertExcursionId))
                .Select(m => m.AlertExcursionId)
                .ToHashSetAsync(ct)
            : [];

        bool SoundsAtTime(AlertExcursionEntity e, DateTime at) => !muted.Contains(e.Id) && IsAlarming(e, at);

        var shown = open
            .OrderByDescending(e => SoundsAtTime(e, now))
            .ThenByDescending(e => IsCritical(e.AlertRule!.Severity))
            .ThenByDescending(e => e.StartedAt)
            .ThenBy(e => e.Id)
            .First();

        // Only the end of a snooze that nothing else outlasts: an acknowledged alarm stays silent past it.
        var soundsFrom = shown.Instances
            .Where(i => i.ResolvedAt == null)
            .Select(i => AlertSnooze.ActiveUntil(i.SnoozedUntil, now))
            .Where(until => until is { } end && SoundsAtTime(shown, end))
            .Min();
        var silenced = !SoundsAtTime(shown, now);

        return new V4AlarmState
        {
            Level = LevelOf(shown.AlertRule!.Severity),
            Type = DisplayTypeOf(shown.AlertRule.ScopeClass, shown.AlertRule.ConditionType, shown.AlertRule.Severity),
            Message = shown.AlertRule.Name,
            TriggeredMills = shown.StartedAt.ToMills(),
            IsAcknowledged = shown.AcknowledgedAt is not null,
            IsSilenced = silenced,
            SilenceExpiresMills = silenced ? soundsFrom?.ToMills() : null,
        };
    }

    private static bool IsCritical(AlertRuleSeverity stored) =>
        AlertRuleMapper.Readable(stored) == AlertRuleSeverity.Critical;

    internal static int LevelOf(AlertRuleSeverity stored) => IsCritical(stored) ? 2 : 1;

    private static string DisplayTypeOf(
        RuleScopeClass scope, AlertConditionType condition, AlertRuleSeverity severity)
    {
        var critical = IsCritical(severity);
        return AlertRuleMapper.Readable(scope) switch
        {
            RuleScopeClass.Low => critical ? "urgent_low" : "low",
            RuleScopeClass.High => critical ? "urgent_high" : "high",
            _ => AlertConditionTypeNames.ToWireString(AlertRuleMapper.Readable(condition)),
        };
    }

    private sealed record AlarmingExcursion(
        Guid InstanceId, Guid ExcursionId, string RuleName, AlertConditionType ConditionType, RuleScopeClass ScopeClass,
        AlertRuleSeverity Severity);

    private static readonly AlertRuleSeverity[] AlarmSeverities = [AlertRuleSeverity.Critical, AlertRuleSeverity.Warning];

    private static bool RaisesAlarm(AlertRuleSeverity severity) => AlarmSeverities.Contains(severity);

    private static readonly Expression<Func<AlertInstanceEntity, AlertRuleSeverity>> RuleSeverity =
        i => i.AlertExcursion!.AlertRule!.Severity;

    private static readonly Expression<Func<AlertInstanceEntity, bool>> RaisesAlarmByRule =
        AlertRuleMapper.SeverityReadsAs(RuleSeverity, AlarmSeverities);

    /// <summary>
    /// The unresolved instances that keep their excursion sounding, at a time. An excursion in
    /// hysteresis counts: it is still open and returns to active without a new dispatch, so an
    /// all-clear sent then would leave it silent if the condition returns. A lapsed snooze counts
    /// too, before the engine resumes it. A silent excursion does not: nothing is sent for it until
    /// its release re-notifies it.
    /// </summary>
    /// <remarks>
    /// The one definition of an alarm that sounds: <see cref="Alarming"/> runs it in the store and
    /// <see cref="IsAlarming"/> in memory, so a clock face sounds exactly what the in-app alarm does.
    /// It takes the excursion apart from the instance because a loaded excursion's instances need not
    /// point back to it.
    /// </remarks>
    private static readonly Expression<Func<AlertExcursionEntity, AlertInstanceEntity, DateTime, bool>> Sounds =
        WithAlarmSeverity((e, i, now) =>
            e.UnevaluableConditionVersion == null
            && e.EndedAt == null
            && e.AcknowledgedAt == null
            && e.SilencedAt == null
            && e.AlertRule != null
            && e.AlertRule.IsEnabled
            && !i.IsTest
            && i.ResolvedAt == null
            && i.SuppressionReason == null
            && (i.SnoozedUntil == null || i.SnoozedUntil <= now));

    private static readonly Func<AlertExcursionEntity, AlertInstanceEntity, DateTime, bool> SoundsInMemory =
        Sounds.Compile();

    private static Expression<Func<AlertExcursionEntity, AlertInstanceEntity, DateTime, bool>> WithAlarmSeverity(
        Expression<Func<AlertExcursionEntity, AlertInstanceEntity, DateTime, bool>> rule)
    {
        var severity = AlertRuleMapper.SeverityReadsAs<AlertExcursionEntity>(e => e.AlertRule!.Severity, AlarmSeverities);
        var body = Expression.AndAlso(
            rule.Body, Substitute.In(severity.Body, severity.Parameters[0], rule.Parameters[0]));
        return Expression.Lambda<Func<AlertExcursionEntity, AlertInstanceEntity, DateTime, bool>>(body, rule.Parameters);
    }

    /// <summary>Whether <paramref name="excursion"/>, loaded with its rule and instances, is alarming.</summary>
    internal static bool IsAlarming(AlertExcursionEntity excursion, DateTime now) =>
        excursion.Instances.Any(i => SoundsInMemory(excursion, i, now));

    /// <remarks>
    /// <see cref="AlertExcursionQueries.OfCondition(IQueryable{AlertInstanceEntity}, bool)"/> repeats
    /// part of <see cref="Sounds"/>; every query over <c>alert_instances</c> goes through it.
    /// </remarks>
    private static IQueryable<AlertInstanceEntity> Alarming(NocturneDbContext db, DateTime now) =>
        db.AlertInstances
            .AsNoTracking()
            .OfCondition()
            .Where(SoundsAt(now));

    /// <summary>
    /// <see cref="Sounds"/> of an instance and its own excursion. The time is read from a holder, as a
    /// captured variable is, so the store sends it as a parameter and keeps one plan for every time.
    /// </summary>
    private static Expression<Func<AlertInstanceEntity, bool>> SoundsAt(DateTime now)
    {
        var instance = Sounds.Parameters[1];
        var excursion = Expression.Property(instance, nameof(AlertInstanceEntity.AlertExcursion));
        var at = Expression.Field(Expression.Constant(new Moment(now)), nameof(Moment.Value));
        var body = Substitute.In(
            Substitute.In(Sounds.Body, Sounds.Parameters[0], excursion), Sounds.Parameters[2], at);
        return Expression.Lambda<Func<AlertInstanceEntity, bool>>(body, instance);
    }

    private sealed class Moment(DateTime value)
    {
        public readonly DateTime Value = value;
    }

    private sealed class Substitute(ParameterExpression parameter, Expression replacement) : ExpressionVisitor
    {
        public static Expression In(Expression body, ParameterExpression parameter, Expression replacement) =>
            new Substitute(parameter, replacement).Visit(body);

        protected override Expression VisitParameter(ParameterExpression node) =>
            node == parameter ? replacement : node;
    }

    /// <summary>
    /// The Nightscout notify for a dispatched excursion, or null for an info rule, which raises no
    /// alarm. The group is the excursion id, which is how an <c>/alarm</c> ack names what to snooze
    /// (<see cref="AlarmAckHandler"/>).
    /// </summary>
    internal static EngineAlarm? Map(AlertPayload payload, bool useMmol, DateTimeOffset now)
    {
        if (payload.AlertType is not { } type || !RaisesAlarm(payload.Severity)) return null;

        var critical = payload.Severity == AlertRuleSeverity.Critical;
        var condition = AlertConditionTypeNames.ToWireString(type);

        // NIGHTSCOUT-COMPAT: Nightscout clients show an alarm's title and message as sent, so the
        // backend renders them, in the tenant's units.
        var message = payload switch
        {
            { GlucoseValue: null } => payload.RuleName,
            { OutsideSensorRange: { } side } => $"BG Now: {side.ToShownText()}",
            { GlucoseValue: { } mgdl } when useMmol =>
                $"BG Now: {GlucoseUnits.FromMgdl((double)mgdl, GlucoseUnit.Mmol).ToString("0.0", CultureInfo.InvariantCulture)} mmol/L",
            { GlucoseValue: { } mgdl } =>
                $"BG Now: {GlucoseUnits.FromMgdl((double)mgdl, GlucoseUnit.MgDl).ToString("0", CultureInfo.InvariantCulture)} mg/dL",
        };

        return new EngineAlarm(
            critical ? EngineAlarmEvents.UrgentAlarm : EngineAlarmEvents.Alarm,
            new NotificationBase
            {
                Level = LevelOf(payload.Severity),
                Title = payload.RuleName,
                Message = message,
                Group = payload.ExcursionId.ToString(),
                Plugin = condition,
                // NIGHTSCOUT-COMPAT: Nightscout names a glucose alarm by its direction.
                EventName = payload.ScopeClass switch
                {
                    RuleScopeClass.Low => "low",
                    RuleScopeClass.High => "high",
                    _ => condition,
                },
                Timestamp = now.ToUnixTimeMilliseconds(),
            });
    }
}
