import { getGlucoseColor } from "./colors.js";
import type { GlucoseChartContext } from "./context.svelte.js";
import type { GlucosePoint } from "./view/chart-data-view.svelte.js";
import { glucoseText, glucoseUnitLabel } from "./format.js";
import { hasReading } from "./marker-hover.js";
import type { ForecastLinePoint } from "./predictions.js";

/** Whether a hovered row is of the forecast, not a reading. */
export const isForecast = (row: object): row is ForecastLinePoint =>
  "isForecast" in row && row.isForecast === true;

interface TooltipRow {
  label: string;
  value: string;
  color: string;
}

/** The glucose the pointer is on: a reading in its own colour, or a value of the forecast. */
export function glucoseTooltipRow(
  chart: Pick<GlucoseChartContext, "view" | "labels" | "glucoseUnits" | "format">,
  hovered: GlucosePoint | ForecastLinePoint
): TooltipRow | undefined {
  const value = `${glucoseText(hovered.sgv, chart.glucoseUnits, chart.format.locale)} ${glucoseUnitLabel(chart.glucoseUnits)}`;
  if (isForecast(hovered))
    return { label: chart.labels.forecast, value, color: "var(--pred-main)" };
  if (!hasReading(hovered) || chart.view.finders.isInvalidReading(hovered)) return undefined;
  return { label: chart.labels.glucose, value, color: hovered.color };
}

/** The fingerstick reading near `time`, written as the glucose row is. */
export function bgCheckTooltipRow(
  chart: Pick<GlucoseChartContext, "view" | "labels" | "glucoseUnits" | "format">,
  time: Date
): TooltipRow | undefined {
  const check = chart.view.finders.findNearbyBgCheck(time);
  if (!check) return undefined;
  return {
    label: chart.labels.fingerstickBg,
    value: `${glucoseText(check.glucose, chart.glucoseUnits, chart.format.locale)} ${glucoseUnitLabel(chart.glucoseUnits)}`,
    color: getGlucoseColor(check.glucose, chart.view.thresholds),
  };
}

/** The fluid intake record near `time`. */
export function fluidTooltipRow(
  chart: Pick<GlucoseChartContext, "view" | "labels">,
  time: Date
): TooltipRow | undefined {
  const fluid = chart.view.finders.findNearbyFluid(time);
  if (!fluid) return undefined;
  return {
    label: chart.labels.fluid,
    value: chart.labels.fluidAmount(fluid.volumeMl.toFixed(0)),
    color: "var(--chart-5)",
  };
}

/**
 * The reading the sensor marked invalid, written as the glucose row is: `hovered` itself when it is
 * one, else the one near it.
 */
export function invalidReadingTooltipRow(
  chart: Pick<GlucoseChartContext, "view" | "labels" | "glucoseUnits" | "format">,
  hovered: GlucosePoint
): TooltipRow | undefined {
  const { finders } = chart.view;
  const reading = finders.isInvalidReading(hovered)
    ? hovered
    : finders.findNearbyInvalidGlucose(hovered.time);
  if (!reading) return undefined;
  return {
    label: chart.labels.sensorError,
    value: `${glucoseText(reading.sgv, chart.glucoseUnits, chart.format.locale)} ${glucoseUnitLabel(chart.glucoseUnits)}`,
    color: "var(--muted-foreground)",
  };
}
