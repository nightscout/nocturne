<script lang="ts">
  import { ChartClipPath, Highlight, getChartContext } from "layerchart";
  import { getGlucoseChartContext } from "../context.svelte.js";
  import { hasReading } from "../marker-hover.js";
  import { isForecast } from "../tooltip-rows.js";
  import type { GlucosePoint } from "../view/chart-data-view.svelte.js";

  const ctx = getGlucoseChartContext();
  const chartCtx = getChartContext<GlucosePoint>();

  function inspect(point: GlucosePoint) {
    // A forecast is not a reading, so there is nothing to inspect.
    if (isForecast(point)) return;
    ctx.inspection?.inspect(
      point.time,
      {
        sgv: point.sgv,
        color: point.color,
        direction: point.direction,
        invalid: ctx.view.finders.isInvalidReading(point),
        outsideSensorRange: point.outsideSensorRange,
      },
      point.dataSource
    );
  }

  // An invalid reading keeps the fill GlucoseTrack draws it with, not the colour of its range.
  const hoveredInvalid = $derived.by(() => {
    const hovered = chartCtx.tooltipState.data;
    return hovered != null && ctx.view.finders.isInvalidReading(hovered);
  });

  // A marker's hover has no reading, so there is no point on the line to draw.
  const hoveredWithoutReading = $derived.by(() => {
    const hovered = chartCtx.tooltipState.data;
    return hovered != null && !hasReading(hovered);
  });
</script>

<ChartClipPath>
  <Highlight
    x={(d) => d.time}
    y={(d) => ctx.layout.glucose.scale(d.sgv)}
    points={
      hoveredWithoutReading ? false : hoveredInvalid ? { class: "fill-muted-foreground" } : true
    }
    lines
    onPointClick={ctx.inspection ? (_e, { data }) => inspect(data) : undefined}
  />
</ChartClipPath>
