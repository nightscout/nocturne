import { getGlucoseColor } from "./colors.js";
import type { GlucoseChartContext } from "./context.svelte.js";
import { glucoseUnitLabel, glucoseValue } from "./format.js";

interface TooltipRow {
  label: string;
  value: string;
  color: string;
}

/** The fingerstick reading near `time`, written as the glucose row is. */
export function bgCheckTooltipRow(
  chart: Pick<GlucoseChartContext, "view" | "labels" | "glucoseUnits">,
  time: Date
): TooltipRow | undefined {
  const check = chart.view.finders.findNearbyBgCheck(time);
  if (!check) return undefined;
  return {
    label: chart.labels.fingerstickBg,
    value: `${glucoseValue(check.glucose, chart.glucoseUnits)} ${glucoseUnitLabel(chart.glucoseUnits)}`,
    color: getGlucoseColor(check.glucose, chart.view.thresholds),
  };
}

/** The reading near `time` the sensor marked invalid, written as the glucose row is. */
export function invalidReadingTooltipRow(
  chart: Pick<GlucoseChartContext, "view" | "labels" | "glucoseUnits">,
  time: Date
): TooltipRow | undefined {
  const reading = chart.view.finders.findNearbyInvalidGlucose(time);
  if (!reading) return undefined;
  return {
    label: chart.labels.sensorError,
    value: `${glucoseValue(reading.sgv, chart.glucoseUnits)} ${glucoseUnitLabel(chart.glucoseUnits)}`,
    color: "var(--muted-foreground)",
  };
}
