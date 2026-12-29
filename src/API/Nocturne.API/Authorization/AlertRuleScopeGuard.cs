using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Engines;
using Nocturne.Core.Alerts.Native;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Authorization;

/// <summary>
/// The read scopes a rule from a request needs, to try it in a replay or to save its conditions. When such a rule
/// fires says what the records it tests hold, so the caller must read each of them;
/// <see cref="AlertReplayReadScopeGuard"/> decides what a replay shows beside that. A stored rule goes on
/// firing whatever its author reads now.
/// </summary>
internal static class AlertRuleScopeGuard
{
    /// <summary>
    /// The read scope of what each kind of condition tests. An empty value tests nothing but the clock or
    /// the alerts themselves; a kind that is absent needs <see cref="Scope.FullAccess"/>.
    /// </summary>
    private static readonly IReadOnlyDictionary<AlertConditionType, string[]> KindScopes =
        new Dictionary<AlertConditionType, string[]>
        {
            [AlertConditionType.Composite] = [],
            [AlertConditionType.Not] = [],
            [AlertConditionType.Sustained] = [],
            [AlertConditionType.TimeOfDay] = [],
            [AlertConditionType.DayOfWeek] = [],
            [AlertConditionType.DoNotDisturb] = [],
            [AlertConditionType.AlertState] = [],
            [AlertConditionType.TrackerAge] = [],

            [AlertConditionType.Threshold] = [Scope.GlucoseRead],
            [AlertConditionType.RateOfChange] = [Scope.GlucoseRead],
            [AlertConditionType.SignalLoss] = [Scope.GlucoseRead],
            [AlertConditionType.Staleness] = [Scope.GlucoseRead],
            [AlertConditionType.Predicted] = [Scope.GlucoseRead],
            [AlertConditionType.Trend] = [Scope.GlucoseRead],
            [AlertConditionType.EventualGlucose] = [Scope.GlucoseRead],
            [AlertConditionType.GlucoseChange] = [Scope.GlucoseRead],
            [AlertConditionType.GlucoseCount] = [Scope.GlucoseRead],
            [AlertConditionType.GlucoseExtreme] = [Scope.GlucoseRead],
            [AlertConditionType.GlucoseBucket] = [Scope.GlucoseRead, Scope.TherapyRead],

            [AlertConditionType.Iob] = [Scope.TreatmentsRead],
            [AlertConditionType.Cob] = [Scope.TreatmentsRead],
            [AlertConditionType.TempBasal] = [Scope.TreatmentsRead],
            [AlertConditionType.TimeSinceLastCarb] = [Scope.TreatmentsRead],
            [AlertConditionType.TimeSinceLastBolus] = [Scope.TreatmentsRead],
            [AlertConditionType.CarbsRequired] = [Scope.TreatmentsRead],
            [AlertConditionType.OverrideActive] = [StateSpanReadScopeGuard.RequiredReadScope(StateSpanCategory.Override)],

            [AlertConditionType.Reservoir] = [Scope.DevicesRead],
            [AlertConditionType.SiteAge] = [Scope.DevicesRead],
            [AlertConditionType.SensorAge] = [Scope.DevicesRead],
            [AlertConditionType.SensorState] = [Scope.DevicesRead],
            [AlertConditionType.LoopStale] = [Scope.DevicesRead],
            [AlertConditionType.LoopEnactionStale] = [Scope.DevicesRead],
            [AlertConditionType.PumpSuspended] = [Scope.DevicesRead],
            [AlertConditionType.PumpBattery] = [Scope.DevicesRead],
            [AlertConditionType.PumpState] = [StateSpanReadScopeGuard.RequiredReadScope(StateSpanCategory.PumpMode)],
            [AlertConditionType.UploaderBattery] = [Scope.DevicesRead],
            [AlertConditionType.TransmitterBattery] = [Scope.DevicesRead],
            [AlertConditionType.SensitivityRatio] = [Scope.DevicesRead],

            [AlertConditionType.SleepSessionActive] = [Scope.SleepRead],
            [AlertConditionType.TimeSinceLastFluid] = [Scope.FoodRead],
        };

    /// <summary>
    /// The first read scope <paramref name="rule"/> needs that <paramref name="grantedScopes"/> does not
    /// satisfy, or null when it needs none.
    /// </summary>
    public static string? FindMissingScope(ReplayRuleOverride rule, IReadOnlySet<string> grantedScopes) =>
        ScopesOf(rule).FirstOrDefault(scope => !Scope.Satisfies(grantedScopes, scope));

    /// <summary>
    /// <see cref="FindMissingScope(ReplayRuleOverride, IReadOnlySet{string})"/> for a rule to be saved, whose
    /// <paramref name="clientConfiguration"/> can hold smart-snooze conditions. They count while smart snooze is off,
    /// because the save that turns it on does not change them.
    /// </summary>
    public static string? FindMissingScope(
        ReplayRuleOverride rule, string? clientConfiguration, IReadOnlySet<string> grantedScopes) =>
        ScopesOf(rule).Concat(SnoozeScopesOf(clientConfiguration))
            .FirstOrDefault(scope => !Scope.Satisfies(grantedScopes, scope));

    private static IEnumerable<string> SnoozeScopesOf(string? clientConfiguration)
    {
        if (SmartSnoozeConditions.StoredConditions(clientConfiguration) is not { } conditions)
            return [];
        try
        {
            return RuleTrees.SnoozeLeaves(conditions).SelectMany(ScopesOf);
        }
        catch (RustAlertEngineException)
        {
            return [Scope.FullAccess];
        }
    }

    /// <summary>
    /// The read scopes of everything the body tests, and the auto-resolve tree while it is enabled. A rule
    /// the engine does not describe needs <see cref="Scope.FullAccess"/>.
    /// </summary>
    public static IReadOnlySet<string> ScopesOf(ReplayRuleOverride rule)
    {
        IReadOnlyList<ConditionLeaf> leaves;
        try
        {
            leaves = RuleTrees.Leaves(
                new AlertRuleSnapshot(
                    Guid.Empty, Guid.Empty, rule.Name, rule.ConditionType, rule.ConditionParams, rule.Severity, "{}", 0,
                    rule.AutoResolveEnabled, rule.AutoResolveParams),
                includeAutoResolve: true);
        }
        catch (RustAlertEngineException)
        {
            return new HashSet<string>(StringComparer.Ordinal) { Scope.FullAccess };
        }
        return leaves.SelectMany(ScopesOf).Concat(ScopesOf(rule.ConditionType)).ToHashSet(StringComparer.Ordinal);
    }

    private static IEnumerable<string> ScopesOf(ConditionLeaf leaf)
    {
        if (leaf.Kind is not { } kind)
            return [Scope.FullAccess];
        if (kind == AlertConditionType.StateSpanActive)
        {
            return [leaf.EnumParam<StateSpanCategory>("category") is { } category
                ? StateSpanReadScopeGuard.RequiredReadScope(category)
                : Scope.FullAccess];
        }
        return leaf.LimitFact() switch
        {
            AlertLimitFact.TargetLow or AlertLimitFact.TargetHigh => [.. ScopesOf(kind), Scope.TherapyRead],
            AlertLimitFact.LatestGlucose => [.. ScopesOf(kind), Scope.GlucoseRead],
            _ => ScopesOf(kind),
        };
    }

    /// <summary>A state span's scope is its category's, which only the leaf names.</summary>
    private static string[] ScopesOf(AlertConditionType kind) =>
        kind == AlertConditionType.StateSpanActive ? [] : KindScopes.GetValueOrDefault(kind, [Scope.FullAccess]);
}
