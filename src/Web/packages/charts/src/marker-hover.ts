import type { GlucoseChartContext } from "./context.svelte.js";
import type { GlucosePoint } from "./view/chart-data-view.svelte.js";

/** What the tooltip is given for a marker: its time and no reading, so its glucose row is left out. */
export function markerHoverPoint(time: Date): GlucosePoint {
  return { time, sgv: 0, color: "var(--muted-foreground)" };
}

/**
 * Whether a tooltip datum carries a glucose reading, as the plot's own hover does and a marker's
 * hover does not.
 */
export function hasReading(point: GlucosePoint | null | undefined): point is GlucosePoint {
  return point != null && point.sgv !== 0;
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
