import {
  AlertLimitFact,
  AlertWindowExtreme,
  ForecastCurve,
  GlucoseBucket,
  PumpModeState,
  SensorState,
  StateSpanCategory,
  TempBasalMetric,
  TransmitterBatteryMetric,
} from "@nocturne/api-client";
import { isTrendBucket } from "./types";

export const ALERT_STATES = ["firing", "delivered", "unacknowledged", "acknowledged"] as const;
export type AlertState = (typeof ALERT_STATES)[number];

function unknownValue(value: never): string {
  return String(value);
}

/** Built per call so wuchale reads them in the current locale. */
export function glucoseBucketLabel(bucket: GlucoseBucket): string {
  switch (bucket) {
    case GlucoseBucket.VeryLow:
      return "Very low";
    case GlucoseBucket.Low:
      return "Low";
    case GlucoseBucket.TightRange:
      return "Tight range";
    case GlucoseBucket.InRange:
      return "In range";
    case GlucoseBucket.High:
      return "High";
    case GlucoseBucket.VeryHigh:
      return "Very high";
    default:
      return unknownValue(bucket);
  }
}

export function unnamedLabel(): string {
  return "Unnamed";
}

export function forecastCurveLabel(curve: ForecastCurve): string {
  switch (curve) {
    case ForecastCurve.Default:
      return "Default forecast";
    case ForecastCurve.Iob:
      return "IOB forecast";
    case ForecastCurve.Cob:
      return "COB forecast";
    case ForecastCurve.Uam:
      return "UAM forecast";
    case ForecastCurve.Zt:
      return "Zero temp forecast";
    default:
      return unknownValue(curve);
  }
}

/** Which reading of a window a condition compares, as the editor's choice names it. */
export function windowExtremeLabel(of: AlertWindowExtreme): string {
  switch (of) {
    case AlertWindowExtreme.Min:
      return "Lowest";
    case AlertWindowExtreme.Max:
      return "Highest";
    default:
      return unknownValue(of);
  }
}

/** The choices for where a glucose condition's limit comes from. */
export function limitSourceLabel(source: "value" | AlertLimitFact): string {
  switch (source) {
    case "value":
      return "Number";
    case AlertLimitFact.TargetLow:
      return "Target low";
    case AlertLimitFact.TargetHigh:
      return "Target high";
    case AlertLimitFact.LatestGlucose:
      return "Latest glucose";
    default:
      return unknownValue(source);
  }
}

/** A fact a limit names, as a summary says it inside a sentence. */
export function limitFactWords(fact: AlertLimitFact): string {
  switch (fact) {
    case AlertLimitFact.TargetLow:
      // @wc-include
      return "target low";
    case AlertLimitFact.TargetHigh:
      // @wc-include
      return "target high";
    case AlertLimitFact.LatestGlucose:
      // @wc-include
      return "latest glucose";
    default:
      return unknownValue(fact);
  }
}

export function sensorStateLabel(state: SensorState): string {
  switch (state) {
    case SensorState.WarmingUp:
      return "Warm-up";
    case SensorState.Ok:
      return "OK";
    case SensorState.CalibrationNeeded:
      return "Calibration necessary";
    case SensorState.Error:
      return "Error";
    case SensorState.Expired:
      return "Expired";
    case SensorState.NoValue:
      return "No value";
    default:
      return unknownValue(state);
  }
}

export function pumpModeLabel(mode: PumpModeState): string {
  switch (mode) {
    case PumpModeState.Automatic:
      return "Automatic";
    case PumpModeState.Limited:
      return "Limited";
    case PumpModeState.Manual:
      return "Manual";
    case PumpModeState.Boost:
      return "Boost";
    case PumpModeState.EaseOff:
      return "Ease off";
    case PumpModeState.Sleep:
      return "Sleep";
    case PumpModeState.Exercise:
      return "Exercise";
    case PumpModeState.Liberty:
      return "Liberty";
    case PumpModeState.Suspended:
      return "Suspended";
    case PumpModeState.Off:
      return "Off";
    default:
      return unknownValue(mode);
  }
}

export function stateSpanCategoryLabel(category: StateSpanCategory): string {
  switch (category) {
    case StateSpanCategory.PumpMode:
      return "Pump mode";
    case StateSpanCategory.PumpConnectivity:
      return "Pump connectivity";
    case StateSpanCategory.Override:
      return "Override";
    case StateSpanCategory.Profile:
      return "Profile";
    case StateSpanCategory.Exercise:
      return "Exercise";
    case StateSpanCategory.Illness:
      return "Illness";
    case StateSpanCategory.Travel:
      return "Travel";
    case StateSpanCategory.DataExclusion:
      return "Data exclusion";
    case StateSpanCategory.TemporaryTarget:
      return "Temporary target";
    case StateSpanCategory.Motion:
      return "Motion";
    case StateSpanCategory.LoopSuspension:
      return "Loop suspension";
    default:
      return unknownValue(category);
  }
}

function isAlertState(value: string): value is AlertState {
  return ALERT_STATES.some((state) => state === value);
}

export function alertStateLabel(state: string): string {
  if (!isAlertState(state)) return state;
  switch (state) {
    case "firing":
      return "Firing";
    case "delivered":
      return "Delivered";
    case "unacknowledged":
      return "Unacknowledged";
    case "acknowledged":
      return "Acknowledged";
    default:
      return unknownValue(state);
  }
}

export function trendBucketLabel(bucket: string): string {
  if (!isTrendBucket(bucket)) return bucket;
  switch (bucket) {
    case "falling_fast":
      return "Falling fast";
    case "falling":
      return "Falling";
    case "flat":
      return "Flat";
    case "rising":
      return "Rising";
    case "rising_fast":
      return "Rising fast";
    default:
      return unknownValue(bucket);
  }
}

export function transmitterBatteryMetricLabel(metric: TransmitterBatteryMetric): string {
  switch (metric) {
    case TransmitterBatteryMetric.VoltageA:
      return "Voltage A";
    case TransmitterBatteryMetric.VoltageB:
      return "Voltage B";
    case TransmitterBatteryMetric.Resistance:
      return "Resistance";
    case TransmitterBatteryMetric.Days:
      return "Age (days)";
    default:
      return unknownValue(metric);
  }
}

export function tempBasalMetricLabel(metric: TempBasalMetric): string {
  switch (metric) {
    case TempBasalMetric.Rate:
      return "Rate (U/h)";
    case TempBasalMetric.PercentOfScheduled:
      return "Percent of scheduled";
    default:
      return unknownValue(metric);
  }
}
