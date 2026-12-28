using System.Text.Json;
using Nocturne.API.Services.Alerts.Conditions;
using Nocturne.Core.Alerts.Native;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.API.Services.Alerts.Engines;

/// <summary>
/// The <see cref="IAlertReplayEngine"/> backed by the Rust engine's replay driver
/// (<c>nocturne_alerts_replay</c>): the whole rule set and every tick in one native call.
/// </summary>
/// <remarks>
/// Rules are mapped from the snapshots the caller passes, never re-read from the database, so a
/// dry-run rule override replays as written.
/// </remarks>
internal sealed class RustAlertReplayEngine(AlertEngineErrors errors) : IAlertReplayEngine
{
    /// <exception cref="ReplayStepLimitException">A rule reached the engine's step bound.</exception>
    /// <exception cref="RustAlertEngineException">The native call failed otherwise.</exception>
    public Task<AlertReplayRun> ReplayAsync(AlertReplayInput input, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        ct.ThrowIfCancellationRequested();

        var request = new RustReplayRequest
        {
            Rules = input.Rules.Select(BuildRule).ToList(),
            Ticks = input.Ticks.Select(t => new RustReplayTick
            {
                At = DateTime.SpecifyKind(t.At, DateTimeKind.Utc),
                Context = RustEnvelopeMapper.BuildContext(t.Context),
                SuppressedRuleIds = t.SuppressedRuleIds.Count == 0 ? null : t.SuppressedRuleIds.ToList(),
                Reading = t.Reading,
            }).ToList(),
            IncludeTicks = input.IncludeTicks,
            IncludeNodes = input.IncludeNodes,
            Until = input.Until is { } until ? DateTime.SpecifyKind(until, DateTimeKind.Utc) : null,
            UndeliveredRuleIds = input.UndeliveredRuleIds is { Count: > 0 } undelivered ? [.. undelivered] : null,
        };
        try
        {
            var response = errors.Track("replay", () => RustAlertEngine.Replay(request));
            return Task.FromResult(ToRun(response, input.Ticks));
        }
        catch (RustAlertEngineException ex) when (
            ex.ReplayStepLimitRule is { } ruleId && input.Rules.FirstOrDefault(r => r.Id == ruleId) is { } rule)
        {
            throw new ReplayStepLimitException(rule.Id, rule.Name, ex);
        }
    }

    /// <summary>
    /// A body whose JSON does not parse goes as a JSON string (<see cref="RuleTrees.Body"/>). The
    /// engine cannot read a string as a payload, so it skips the rule on every tick.
    /// </summary>
    private static RustAlertRule BuildRule(AlertRuleSnapshot rule) => new()
    {
        Id = rule.Id,
        ConditionType = AlertConditionTypeNames.ToWireString(rule.ConditionType),
        ConditionParams = RuleTrees.Body(rule.ConditionType, rule.ConditionParams),
        AutoResolveEnabled = rule.AutoResolveEnabled,
        AutoResolveParams = rule.AutoResolveEnabled ? RuleTrees.AutoResolve(rule.AutoResolveParams) : null,
        OnUnknown = rule.OnUnknown,
        GlucoseFreshnessMinutes = rule.GlucoseFreshnessMinutes,
        Supersedes = rule.Supersedes is { Count: > 0 } supersedes ? [.. supersedes] : null,
        Severity = rule.Severity,
    };

    private static AlertReplayRun ToRun(RustReplayResponse response, IReadOnlyList<AlertReplayTick> ticks) => new(
        response.Order!,
        response.Events!.Select(e => new AlertReplayRunEvent(
            Utc(e.At), e.RuleId, Transition(e.Kind), RustEnvelopeMapper.MetByFromWire(
                e.MetBy, ticks.LastOrDefault(t => Utc(t.At) <= Utc(e.At))?.Context.LatestOutsideSensorRange))).ToList(),
        response.LeafTransitions!.Select(log => new AlertReplayRuleLeafLog(
            log.RuleId,
            log.Leaves.Select(leaf => new LeafTransitionLog(leaf.LeafId, Points(leaf.Points))).ToList())).ToList(),
        response.Ticks?.Select(t => new AlertReplayTickOutcome(
            Utc(t.At),
            t.Rules.Select(r => new AlertReplayRuleTick(r.RuleId, r.Skipped, r.Met ?? false, r.Firing ?? false, r.Unknown)).ToList()))
            .ToList(),
        response.NodeTransitions?.Select(log => new AlertReplayRuleNodeLog(
            log.RuleId,
            log.Nodes.Select(node => new ConditionTruthLog(node.NodeId, Points(node.Points))).ToList())).ToList());

    private static List<TruthPoint> Points(List<RustReplayTruthPoint> points) =>
        points.Select(p => new TruthPoint(p.AtMs, p.Value, p.Unknown)).ToList();

    private static AlertReplayTransition Transition(RustReplayEventKind kind) => kind switch
    {
        RustReplayEventKind.Fired => AlertReplayTransition.Fired,
        RustReplayEventKind.SuppressedByDnd => AlertReplayTransition.SuppressedByDnd,
        RustReplayEventKind.Superseded => AlertReplayTransition.Superseded,
        RustReplayEventKind.HysteresisStarted => AlertReplayTransition.HysteresisStarted,
        RustReplayEventKind.HysteresisResumed => AlertReplayTransition.HysteresisResumed,
        RustReplayEventKind.Closed => AlertReplayTransition.Closed,
        RustReplayEventKind.AutoResolved => AlertReplayTransition.AutoResolved,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
