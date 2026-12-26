import type { GlucoseChartContext } from "./context.svelte.js";
import type { ChartDataView, GlucosePoint } from "./view/chart-data-view.svelte.js";
import { drawnSegmentEnd } from "./view/glucose-runs.js";
import { TREATMENT_PROXIMITY_MS } from "./view/proximity.js";

/** What the tooltip is given for a marker: its time and no reading, so its glucose row is left out. */
export function markerHoverPoint(time: Date): GlucosePoint {
  return { time, sgv: 0, color: "var(--muted-foreground)" };
}

/**
 * Whether a tooltip datum carries a glucose reading. A marker's hover does not, nor does a row of
 * another series, which has no `sgv` at all.
 */
export function hasReading(point: GlucosePoint | null | undefined): point is GlucosePoint {
  return point != null && Number.isFinite(point.sgv) && point.sgv !== 0;
}

/**
 * The time a row answers the plot's pointer search at, or undefined to be passed over. The search
 * covers the rows of every mark, so an IOB or COB row would hide the reading beside it. One is
 * passed over wherever the glucose line is drawn, and elsewhere within the proximity window of a
 * reading; the rest still open the tooltip.
 */
export function plotHoverTime(
  view: Pick<ChartDataView, "glucoseData" | "hoverGlucoseData" | "finders">,
  row: { time: Date; sgv?: number }
): Date | undefined {
  if (row.time === undefined || row.sgv !== undefined) return row.time;
  if (drawnSegmentEnd(view.glucoseData, row.time.getTime()) !== null) return undefined;
  const nearest = view.finders.findSeriesValue(view.hoverGlucoseData, row.time);
  if (!nearest) return row.time;
  const gap = Math.abs(nearest.time.getTime() - row.time.getTime());
  return gap < TREATMENT_PROXIMITY_MS ? undefined : row.time;
}

/**
 * Handlers that open the chart's tooltip for a marker's time where no reading in the plot's hover
 * data is within the proximity window of it. Where one is, or the host has no view of readings, the
 * handlers do nothing, so the host's own search keeps the tooltip. `pointermove` stops here when
 * they take over, so the plot's search does not replace the tooltip.
 */
export function markerHover(
  chart: { tooltip: { show: (e: PointerEvent, data: GlucosePoint) => void } },
  ctx: Pick<GlucoseChartContext, "view">,
  time: Date
) {
  const takesOver = () => ctx.view != null && ctx.view.finders.findNearbyGlucose(time) == null;
  const show = (e: PointerEvent) => chart.tooltip.show(e, markerHoverPoint(time));
  return {
    onpointerenter: (e: PointerEvent) => {
      if (takesOver()) show(e);
    },
    onpointermove: (e: PointerEvent) => {
      if (!takesOver()) return;
      e.stopPropagation();
      show(e);
    },
  };
}

/**
 * Handlers for a mark whose text is only in the tooltip: they open it at the mark's own time
 * wherever the pointer is on the mark, also where a reading is near. The plot's search would take
 * the reading under the pointer, which on a dense chart is too far from the mark to show its text.
 */
export function textMarkerHover(
  chart: { tooltip: { show: (e: PointerEvent, data: GlucosePoint) => void } },
  ctx: Pick<GlucoseChartContext, "view">,
  time: Date
) {
  const show = (e: PointerEvent) => {
    const { finders } = ctx.view;
    const reading = finders.findNearbyGlucose(time);
    const valid = reading && !finders.isInvalidReading(reading);
    chart.tooltip.show(e, valid ? { ...reading, time } : markerHoverPoint(time));
  };
  return {
    onpointerenter: show,
    onpointermove: (e: PointerEvent) => {
      e.stopPropagation();
      show(e);
    },
  };
}
