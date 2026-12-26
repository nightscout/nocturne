import {
  AlertConditionType,
  AlertReplayEventKind,
  AlertRuleSeverity,
  type AlertReplayResult,
  type AlertRuleResponse,
  type ChartThresholdsDto,
  type DashboardChartData,
  type FactSnapshotPoint,
} from "@nocturne/api-client";
import { transformChartData, type TransformedChartData } from "@nocturne/charts/core";
import {
  wirePayload,
  withSchemaVersion,
  type ConditionNode,
  type ReplayResult,
  type ReplayTick,
  type Severity,
  type SimRule,
} from "./wire";
import { carbsOnBoard, insulinOnBoard, tickTimes, type Scenario } from "./fixtures";

/**
 * The engine's own event kinds the app's replay reports: each opening and close, not the hysteresis
 * transitions.
 */
const EVENT_KINDS: Partial<Record<ReplayResult["events"][number]["kind"], AlertReplayEventKind>> = {
  fired: AlertReplayEventKind.Fired,
  suppressed_by_dnd: AlertReplayEventKind.SuppressedByDnd,
  closed: AlertReplayEventKind.Closed,
  auto_resolved: AlertReplayEventKind.AutoResolved,
};

const CONDITION_TYPES: Record<ConditionNode["type"], AlertConditionType> = {
  composite: AlertConditionType.Composite,
  not: AlertConditionType.Not,
  sustained: AlertConditionType.Sustained,
  threshold: AlertConditionType.Threshold,
  rate_of_change: AlertConditionType.RateOfChange,
  signal_loss: AlertConditionType.SignalLoss,
  time_of_day: AlertConditionType.TimeOfDay,
  cob: AlertConditionType.Cob,
  iob: AlertConditionType.Iob,
  time_since_last_carb: AlertConditionType.TimeSinceLastCarb,
};

const SEVERITIES: Record<Severity, AlertRuleSeverity> = {
  critical: AlertRuleSeverity.Critical,
  warning: AlertRuleSeverity.Warning,
  info: AlertRuleSeverity.Info,
};

/**
 * Each rule as the app's API returns one: the root node's payload is `conditionParams`, and each
 * tree names its schema.
 */
export function ruleResponses(rules: SimRule[]): AlertRuleResponse[] {
  return rules.map((rule, index) => ({
    id: rule.id,
    name: rule.name,
    severity: SEVERITIES[rule.severity],
    conditionType: CONDITION_TYPES[rule.condition.type],
    conditionParams: withSchemaVersion(wirePayload(rule.condition)),
    isEnabled: true,
    sortOrder: index,
    autoResolveEnabled: rule.autoResolve !== undefined,
    autoResolveParams: rule.autoResolve ? withSchemaVersion(rule.autoResolve) : undefined,
  }));
}

/** The fact keys the app's rule sidebar reads a leaf's current value from (factSnapshot.ts). */
function factTimelines(ticks: ReplayTick[]): Record<string, FactSnapshotPoint[]> {
  const timelines: Record<string, FactSnapshotPoint[]> = {
    latest_glucose: [],
    trend_rate: [],
    iob: [],
    cob: [],
    time_since_last_carb_minutes: [],
  };
  for (const { at, context } of ticks) {
    const atMs = Date.parse(at);
    const push = (key: string, value: number | undefined) => {
      if (value !== undefined) timelines[key].push({ atMs, value });
    };
    push("latest_glucose", context.latest_value);
    push("trend_rate", context.trend_rate);
    push("iob", context.iob_units);
    push("cob", context.cob_grams);
    push(
      "time_since_last_carb_minutes",
      context.last_carb_at === undefined
        ? undefined
        : (atMs - Date.parse(context.last_carb_at)) / 60_000
    );
  }
  return timelines;
}

function evaluationsByRule(replayed: ReplayResult): Record<string, number[]> {
  const evaluations: Record<string, number[]> = {};
  for (const { at, rules } of replayed.ticks) {
    for (const rule of rules)
      if (!("skipped" in rule)) (evaluations[rule.rule_id] ??= []).push(Date.parse(at));
  }
  return evaluations;
}

/**
 * When the alert the event at `index` opened ended, as the app's API states it; undefined on a
 * close.
 */
function endedAt(events: ReplayResult["events"], index: number): string | undefined {
  const opening = events[index];
  if (isClose(opening.kind)) return undefined;
  return events.slice(index + 1).find((e) => e.rule_id === opening.rule_id && isClose(e.kind))?.at;
}

function isClose(kind: ReplayResult["events"][number]["kind"]): boolean {
  return kind === "closed" || kind === "auto_resolved";
}

/** The engine's replay in the shape the app's replay endpoint returns. */
export function replayResult(
  scenario: Scenario,
  rules: SimRule[],
  ticks: ReplayTick[],
  replayed: ReplayResult
): AlertReplayResult {
  const byId = new Map(rules.map((r) => [r.id, r]));
  return {
    windowStart: new Date(scenario.start).toISOString(),
    windowEnd: new Date(scenario.end).toISOString(),
    events: replayed.events.flatMap((e, index) => {
      const kind = EVENT_KINDS[e.kind];
      const rule = byId.get(e.rule_id);
      return kind && rule
        ? [
            {
              at: e.at,
              endedAt: endedAt(replayed.events, index),
              ruleId: e.rule_id,
              ruleName: rule.name,
              severity: SEVERITIES[rule.severity],
              kind,
            },
          ]
        : [];
    }),
    leafTransitionsByRule: Object.fromEntries(
      replayed.leaf_transitions.map((log) => [
        log.rule_id,
        log.leaves.map((leaf) => ({
          leafId: leaf.leaf_id,
          points: leaf.points.map((p) => ({
            atMs: p.at_ms,
            value: p.value,
            unknown: p.unknown,
          })),
        })),
      ])
    ),
    evaluationsByRule: evaluationsByRule(replayed),
    factTimelines: factTimelines(ticks),
  };
}

/** The cut-points the chart-data endpoint sends with a series (`ChartThresholdsBuilder`). */
// Stryker disable next-line ObjectLiteral: the chart resolves an empty cut-point set to these same four numbers
const THRESHOLDS: ChartThresholdsDto = { veryLow: 54, low: 70, high: 180, veryHigh: 250 };

/** The scenario as the app's chart-data endpoint would return it, transformed as the app does. */
export function chartData(scenario: Scenario): TransformedChartData {
  const series = (of: (s: Scenario, t: number) => number) =>
    tickTimes(scenario).map((t) => ({
      timestamp: t,
      value: Math.round(of(scenario, t) * 100) / 100,
    }));
  const iobSeries = series(insulinOnBoard);
  const cobSeries = series(carbsOnBoard);
  const dto: DashboardChartData = {
    glucoseData: scenario.readings.map((r) => ({ time: r.at, sgv: r.mgdl })),
    carbMarkers: scenario.carbs.map((c) => ({
      time: c.at,
      carbs: c.grams,
      label: c.label,
      treatmentId: `carbs-${c.at}`,
    })),
    bolusMarkers: scenario.boluses
      .filter((b) => b.at >= scenario.start)
      .map((b) => ({ time: b.at, insulin: b.units, treatmentId: `bolus-${b.at}` })),
    iobSeries,
    cobSeries,
    minIob: Math.min(0, ...iobSeries.map((p) => p.value)),
    maxIob: Math.max(1, ...iobSeries.map((p) => p.value)),
    maxCob: Math.max(10, ...cobSeries.map((p) => p.value)),
    maxBasalRate: 0,
    thresholds: THRESHOLDS,
  };
  return transformChartData(dto);
}
