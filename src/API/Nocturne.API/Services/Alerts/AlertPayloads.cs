using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Alerts;

internal static class AlertPayloads
{
    public static AlertPayload Build(
        AlertRuleSnapshot rule,
        SensorContext context,
        Guid tenantId,
        Guid excursionId,
        Guid instanceId,
        TenantAlertContext? tenant,
        int activeExcursionCount,
        DateTime now) => new()
        {
            AlertType = rule.ConditionType,
            ScopeClass = rule.ScopeClass,
            RuleName = rule.Name,
            GlucoseValue = context.LatestValue,
            OutsideSensorRange = context.LatestOutsideSensorRange,
            Trend = null,
            TrendRate = ShownRate(context),
            ReadingTimestamp = context.LatestTimestamp ?? now,
            ExcursionId = excursionId,
            InstanceId = instanceId,
            TenantId = tenantId,
            SubjectName = SubjectNameOf(tenant),
            ActiveExcursionCount = activeExcursionCount,
            Severity = rule.Severity,
        };

    /// <summary>
    /// A stored <paramref name="payload"/> with the glucose of <paramref name="current"/>, for a send later
    /// than the one it was built for: with no value there is none, never the old one. A notice carries none
    /// and stays as it is.
    /// </summary>
    public static AlertPayload WithReading(AlertPayload payload, SensorContext current, DateTime now) =>
        payload.Kind.IsNotice()
            ? payload
            : payload with
            {
                GlucoseValue = current.LatestValue,
                OutsideSensorRange = current.LatestOutsideSensorRange,
                TrendRate = ShownRate(current),
                ReadingTimestamp = current.LatestValue is null ? now : current.LatestTimestamp ?? now,
            };

    /// <summary>
    /// The rate the alert's texts draw an arrow for: none for a flat one beside LOW or HIGH (<see cref="SensorRangeSide"/>).
    /// </summary>
    private static decimal? ShownRate(SensorContext context) =>
        context.TrendRate is { } rate && context.LatestOutsideSensorRange is not null
            && DirectionExtensions.FromRate(rate) == Direction.Flat
            ? null
            : context.TrendRate;

    /// <summary>
    /// The notice that a rule cannot be evaluated, or with <paramref name="kind"/>
    /// <see cref="AlertPayloadKind.PartlyUnevaluable"/> that part of it cannot: no glucose value or
    /// trend. The condition type is null for a rule whose stored one is not a member. A
    /// <see cref="AlertPayloadKind.ForecastOff"/> notice names the setting in <paramref name="missingSetting"/>.
    /// </summary>
    public static AlertPayload Unevaluable(
        string ruleName,
        AlertConditionType? conditionType,
        AlertRuleSeverity severity,
        Guid tenantId,
        Guid excursionId,
        Guid instanceId,
        TenantAlertContext? tenant,
        int activeExcursionCount,
        DateTime now,
        AlertPayloadKind kind = AlertPayloadKind.Unevaluable,
        MissingTherapySetting? missingSetting = null) => new()
        {
            Kind = kind,
            AlertType = conditionType,
            RuleName = ruleName,
            GlucoseValue = null,
            Trend = null,
            TrendRate = null,
            ReadingTimestamp = now,
            ExcursionId = excursionId,
            InstanceId = instanceId,
            TenantId = tenantId,
            SubjectName = SubjectNameOf(tenant),
            ActiveExcursionCount = activeExcursionCount,
            Severity = severity,
            MissingSetting = missingSetting,
        };

    /// <summary>
    /// The notice that a rule's hold reached the engine's bound: as <see cref="Unevaluable"/>, with
    /// the facts it waits for, of kind <see cref="AlertPayloadKind.HeldClosed"/> when an alert was
    /// open at the bound and so is closed by it.
    /// </summary>
    public static AlertPayload Held(
        string ruleName,
        AlertConditionType conditionType,
        AlertRuleSeverity severity,
        bool closedAlert,
        IReadOnlyList<HeldFact> facts,
        Guid tenantId,
        Guid excursionId,
        Guid instanceId,
        TenantAlertContext? tenant,
        int activeExcursionCount,
        DateTime now) =>
        Unevaluable(ruleName, conditionType, severity, tenantId, excursionId, instanceId, tenant, activeExcursionCount, now)
            with
        {
            Kind = closedAlert ? AlertPayloadKind.HeldClosed : AlertPayloadKind.Held,
            HeldFacts = facts,
        };

    /// <summary>
    /// What became of an alert already sent, without its kind and time: as <see cref="Unevaluable"/>, no
    /// glucose value or trend.
    /// </summary>
    public static AlertPayload FollowUp(
        AlertRuleSnapshot rule,
        Guid tenantId,
        Guid excursionId,
        Guid instanceId,
        TenantAlertContext? tenant,
        int activeExcursionCount,
        DateTime now) =>
        Unevaluable(rule.Name, rule.ConditionType, rule.Severity, tenantId, excursionId, instanceId, tenant, activeExcursionCount, now);

    private static string SubjectNameOf(TenantAlertContext? tenant) => tenant?.AlertSubjectName ?? "Unknown";

    public static AlertPayload Test(
        AlertConditionType type, string ruleName, AlertRuleSeverity severity, Guid tenantId, DateTime now) => new()
        {
            AlertType = type,
            RuleName = $"[Test] {ruleName}",
            Severity = severity,
            TenantId = tenantId,
            GlucoseValue = null,
            Trend = null,
            TrendRate = null,
            ReadingTimestamp = now,
            SubjectName = "Test fire",
            ExcursionId = Guid.Empty,
            InstanceId = Guid.Empty,
            ActiveExcursionCount = 0,
        };
}
