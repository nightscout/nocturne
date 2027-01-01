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

/** The value of `reading` in the person's unit, or the word for a reading past the sensor's range. */
export function readingValue(
  chart: Pick<GlucoseChartContext, "labels" | "glucoseUnits" | "format">,
  reading: Pick<GlucosePoint, "sgv" | "outsideSensorRange">
): string {
  if (reading.outsideSensorRange === "Below") return chart.labels.belowSensorRange;
  if (reading.outsideSensorRange === "Above") return chart.labels.aboveSensorRange;
  return `${glucoseText(reading.sgv, chart.glucoseUnits, chart.format.locale)} ${glucoseUnitLabel(chart.glucoseUnits)}`;
}

/** The glucose the pointer is on: a reading in its own colour, or a value of the forecast. */
export function glucoseTooltipRow(
  chart: Pick<GlucoseChartContext, "view" | "labels" | "glucoseUnits" | "format">,
  hovered: GlucosePoint | ForecastLinePoint
): TooltipRow | undefined {
  if (isForecast(hovered)) {
    const { sgv } = hovered;
    return {
      label: chart.view.predictionData?.isEstimate
        ? chart.labels.forecastEstimate
        : chart.labels.forecast,
      value: readingValue(chart, { sgv }),
      color: "var(--pred-main)",
    };
  }
  if (!hasReading(hovered) || chart.view.finders.isInvalidReading(hovered)) return undefined;
  return { label: chart.labels.glucose, value: readingValue(chart, hovered), color: hovered.color };
}

/** What the sensor read where the pointer is, when the glucose row names the smoothed value. */
export function unsmoothedTooltipRow(
  chart: Pick<GlucoseChartContext, "view" | "labels" | "glucoseUnits" | "format" | "legend">,
  hovered: GlucosePoint | ForecastLinePoint
): TooltipRow | undefined {
  if (!chart.legend?.unsmoothed || isForecast(hovered) || hovered.unsmoothed === undefined) return;
  if (chart.view.finders.isInvalidReading(hovered)) return;
  return {
    label: chart.labels.unsmoothed,
    value: readingValue(chart, { ...hovered, sgv: hovered.unsmoothed }),
    color: "var(--muted-foreground)",
  };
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

/** The notes near `time`, those of a dose included. */
export function noteTooltipRows(
  chart: Pick<GlucoseChartContext, "view" | "labels">,
  time: Date
): (TooltipRow & { id: string })[] {
  return chart.view.finders.findNearbyNotes(time).map((note) => ({
    id: note.id,
    label: note.author ? chart.labels.noteFrom(note.author) : chart.labels.note,
    value: note.text,
    color: "var(--muted-foreground)",
  }));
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
