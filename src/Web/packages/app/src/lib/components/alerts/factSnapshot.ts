import { SensorRangeSide, type FactSnapshotPoint } from "@nocturne/api-client";
import type { ConditionNode } from "./types";
import { formatMinutesDuration } from "#lib/utils/duration.svelte.js";
import { wholePercent } from "#lib/utils/formatting.js";
import { shownGlucoseWithUnit } from "#lib/utils/shown-glucose.svelte.js";
import { ratePerMinuteText } from "./summarizeCondition.svelte";
import {
  boundedReservoirText,
  daysText,
  gramsText,
  hoursText,
  tempBasalRateText,
  unitsText,
} from "./leafValueText.svelte";

/**
 * Sparse-time-series lookup over the per-tick numeric fact snapshots emitted by
 * <c>AlertReplayService</c>. Mirrors the shape of <see cref="LeafTransitionLog"/> but for decimal
 * values instead of booleans, keyed by the snake_case wire name declared on the matching
 * <c>SensorContext</c> property's <c>[ReplayFact]</c> attribute.
 */
export class FactSnapshotLog {
  private readonly points = new Map<string, FactSnapshotPoint[]>();

  constructor(byKey: Record<string, FactSnapshotPoint[] | undefined>) {
    for (const key of Object.keys(byKey)) {
      const arr = byKey[key];
      if (!arr) continue;
      const sorted = arr
        .filter((p): p is FactSnapshotPoint => p?.atMs !== undefined && p?.value !== undefined)
        .slice()
        .sort((a, b) => (a.atMs ?? 0) - (b.atMs ?? 0));
      this.points.set(key, sorted);
    }
  }

  /**
   * Returns the fact's value as of <paramref name="atMs"/>, or <c>undefined</c> when no snapshot is
   * available (the fact wasn't observed in this replay, or the query precedes the first emitted
   * point).
   */
  valueAt(factKey: string, atMs: number): number | undefined {
    const points = this.points.get(factKey);
    if (!points || points.length === 0) return undefined;
    const first = points[0].atMs ?? 0;
    if (atMs < first) return undefined;

    let lo = 0;
    let hi = points.length - 1;
    while (lo < hi) {
      const mid = (lo + hi + 1) >>> 1;
      if ((points[mid].atMs ?? 0) <= atMs) lo = mid;
      else hi = mid - 1;
    }
    return points[lo].value;
  }
}

export type LeafFactBinding = {
  factKey: string;
  format: (value: number) => string;
  /** How the value reads while a 0 or 1 fact beside it is 1; the first that is wins. */
  when?: { factKey: string; format: (value: number) => string }[];
};

/**
 * Resolves a <see cref="ConditionNode"/> to (factKey, formatter) so the rule sidebar can annotate
 * comparison-style leaves with the fact's current value at the playhead. Returns <c>null</c> for
 * non-numeric leaves (composite/not/sustained wrappers, predicted, trend, time_of_day,
 * glucose_bucket, day_of_week, pump_state, state_span_active, do_not_disturb, alert_state,
 * signal_loss, tracker_age). The fact keys match the snake_case wire names on the backend's
 * <c>[ReplayFact]</c> attributes — keep both sides in sync if you add a new comparison leaf.
 */
export function leafFactBinding(node: ConditionNode): LeafFactBinding | null {
  switch (node.type) {
    case "threshold":
      return {
        factKey: "latest_glucose",
        format: (v) => shownGlucoseWithUnit(v, undefined),
        when: [
          {
            factKey: "latest_glucose_is_below_sensor_range",
            format: (v) => shownGlucoseWithUnit(v, SensorRangeSide.Below),
          },
          {
            factKey: "latest_glucose_is_above_sensor_range",
            format: (v) => shownGlucoseWithUnit(v, SensorRangeSide.Above),
          },
        ],
      };
    case "rate_of_change":
      return {
        factKey: "trend_rate",
        format: ratePerMinuteText,
      };
    case "staleness":
      return { factKey: "staleness_minutes", format: formatMinutesDuration };
    case "iob":
      return { factKey: "iob", format: (v) => unitsText(v, 2) };
    case "cob":
      return { factKey: "cob", format: gramsText };
    case "reservoir":
      return {
        factKey: "reservoir",
        format: (v) => unitsText(v, 1),
        when: [{ factKey: "reservoir_is_upper_bound", format: boundedReservoirText }],
      };
    case "site_age":
      return { factKey: "site_age_hours", format: hoursText };
    case "sensor_age":
      return { factKey: "sensor_age_days", format: daysText };
    case "loop_stale":
      return { factKey: "loop_stale_minutes", format: formatMinutesDuration };
    case "loop_enaction_stale":
      return { factKey: "loop_enaction_stale_minutes", format: formatMinutesDuration };
    case "pump_battery":
      return {
        factKey: "pump_battery_percent",
        format: (v) => wholePercent(v),
      };
    case "uploader_battery":
      return {
        factKey: "uploader_battery_percent",
        format: (v) => wholePercent(v),
      };
    case "transmitter_battery": {
      const metric = node.transmitter_battery?.metric;
      if (!metric) return null;
      return {
        factKey: `transmitter_${metric}`,
        format: (v) => (metric === "days" ? daysText(v, 0) : `${Math.round(v)}`),
      };
    }
    case "temp_basal":
      // Only the rate metric has a current-value snapshot; percent-of-scheduled
      // would need a separate fact.
      if (node.temp_basal?.metric !== "rate") return null;
      return {
        factKey: "temp_basal_rate",
        format: tempBasalRateText,
      };
    case "sensitivity_ratio":
      return { factKey: "sensitivity_ratio", format: (v) => v.toFixed(2) };
    case "time_since_last_carb":
      return { factKey: "time_since_last_carb_minutes", format: formatMinutesDuration };
    case "time_since_last_bolus":
      return {
        factKey: "time_since_last_bolus_minutes",
        format: formatMinutesDuration,
      };
    case "time_since_last_fluid":
      return {
        factKey: "time_since_last_fluid_minutes",
        format: formatMinutesDuration,
      };
    default:
      return null;
  }
}

export function leafFactText(
  node: ConditionNode,
  log: FactSnapshotLog,
  atMs: number
): string | null {
  const binding = leafFactBinding(node);
  if (!binding) return null;
  const v = log.valueAt(binding.factKey, atMs);
  if (v === undefined) return null;
  const format =
    binding.when?.find((w) => log.valueAt(w.factKey, atMs) === 1)?.format ?? binding.format;
  return format(v);
}
