import type { GlucosePoint } from "./view/chart-data-view.svelte.js";

/** What the tooltip is given for a marker: its time and no reading, so its glucose row is left out. */
export function markerHoverPoint(time: Date): GlucosePoint {
  return { time, sgv: 0, color: "var(--muted-foreground)" };
}

/**
 * Handlers that open the chart's tooltip for a marker's time, where no reading sits near it for
 * the pointer to find. `pointermove` stops here so the plot's own search does not replace it.
 */
export function markerHover(chart: { tooltip: { show: (e: PointerEvent, data: GlucosePoint) => void } }, time: Date) {
  const show = (e: PointerEvent) => chart.tooltip.show(e, markerHoverPoint(time));
  return {
    onpointerenter: show,
    onpointermove: (e: PointerEvent) => {
      e.stopPropagation();
      show(e);
    },
  };
}
