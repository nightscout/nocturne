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
