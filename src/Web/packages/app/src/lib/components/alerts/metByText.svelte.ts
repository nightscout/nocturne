import {
  AlertConditionType,
  AlertLimitFact,
  ForecastCurve,
  SensorRangeSide,
  type AlertMetPoint,
} from "@nocturne/api-client";
import { bgLabel, bgText } from "#lib/utils/formatting.js";
import { shownGlucose } from "#lib/utils/shown-glucose.svelte.js";
import { minutesText } from "#lib/utils/count-phrases.svelte.js";
import { isStringEnumMember } from "#lib/utils/type-guards.js";
import { forecastCurveLabel } from "./alert-labels.svelte";
import { factLimitPhrase } from "./summarizeCondition.svelte";

/**
 * What one condition of an alert met its limit with when the alert started: the forecast curve, how
 * far ahead and the value, or the loop's value. `null` for a kind that says none.
 */
export function metPointText(point: AlertMetPoint): string | null {
  if (point.value === undefined) return null;
  const value = `${bgText(point.value)} ${bgLabel()}`;
  switch (point.kind) {
    case AlertConditionType.Threshold:
      return withLimit(
        point.outsideSensorRange
          ? `Glucose: ${shownGlucose(point.value, point.outsideSensorRange)}`
          : `Glucose: ${value}`,
        point
      );
    case AlertConditionType.Predicted: {
      // A forecast's first point is the glucose it starts from, so nothing there is predicted.
      if (point.offsetMinutes === 0) {
        return withLimit(
          point.outsideSensorRange ? `Glucose now (estimate): ${value}` : `Glucose now: ${value}`,
          point
        );
      }
      const name = point.curve ? forecastCurveLabel(point.curve) : forecastLabel();
      const curve = point.outsideSensorRange ? `${name} (estimate)` : name;
      return withLimit(
        point.offsetMinutes === undefined
          ? `${curve}: ${value}`
          : `${curve}: ${value} in ${minutesText(point.offsetMinutes)}`,
        point
      );
    }
    case AlertConditionType.EventualGlucose:
      return withLimit(
        point.outsideSensorRange
          ? `Eventual glucose (estimate): ${value}`
          : `Eventual glucose: ${value}`,
        point
      );
    case AlertConditionType.CarbsRequired:
      return `Carbs needed: ${point.value} g`;
    default:
      return null;
  }
}

function forecastLabel(): string {
  return "Forecast";
}

/**
 * The number compared with first, then the fact it came from; a limit the rule gives as a number is
 * not said.
 */
function withLimit(met: string, point: AlertMetPoint): string {
  if (!point.limitFact || point.limit === undefined) return met;
  const source = factLimitPhrase(point.limitFact, point.limitOffset ?? 0);
  const fromStandIn =
    point.limitFact === AlertLimitFact.LatestGlucose ? point.outsideSensorRange : undefined;
  if (fromStandIn && !point.limitOffset)
    return `${met}, limit ${shownGlucose(point.limit, fromStandIn)} (${source})`;
  return fromStandIn
    ? `${met}, limit (estimate) ${bgText(point.limit)} ${bgLabel()} (${source})`
    : `${met}, limit ${bgText(point.limit)} ${bgLabel()} (${source})`;
}

const numberOrNone = (value: unknown): number | undefined =>
  typeof value === "number" ? value : undefined;

/** The met points a notification carries in its metadata; one this build cannot read is left out. */
export function metPointsOf(metadata: unknown): AlertMetPoint[] {
  if (!Array.isArray(metadata)) return [];
  return metadata.flatMap((entry: unknown) => {
    if (typeof entry !== "object" || entry === null) return [];
    const raw: Partial<Record<keyof AlertMetPoint, unknown>> = entry;
    if (!isStringEnumMember(AlertConditionType, raw.kind)) return [];
    if (raw.curve !== undefined && !isStringEnumMember(ForecastCurve, raw.curve)) return [];
    if (raw.limitFact !== undefined && !isStringEnumMember(AlertLimitFact, raw.limitFact)) {
      return [];
    }
    return [
      {
        leafId: numberOrNone(raw.leafId),
        kind: raw.kind,
        curve: raw.curve,
        offsetMinutes: numberOrNone(raw.offsetMinutes),
        value: numberOrNone(raw.value),
        limit: numberOrNone(raw.limit),
        limitFact: raw.limitFact,
        limitOffset: numberOrNone(raw.limitOffset),
        outsideSensorRange: isStringEnumMember(SensorRangeSide, raw.outsideSensorRange)
          ? raw.outsideSensorRange
          : undefined,
      },
    ];
  });
}
