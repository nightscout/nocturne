<script lang="ts">
  import { appChartContext } from "../app-chart-context.svelte";
  import { Chart, Rule, Svg } from "layerchart";
  import { scaleTime } from "d3-scale";
  import { TemporaryTargetTrack } from "@nocturne/charts";
  import { partialView, setGlucoseChartContext } from "@nocturne/charts";
  import { computeTrackLayout } from "@nocturne/charts/core";
  import type { DisplayTemporaryTargetSpan } from "@nocturne/charts";

  interface Props {
    spans: DisplayTemporaryTargetSpan[];
    from: Date;
    to: Date;
    /** Draws a glucose rule at this mg/dL the way ThresholdRule does. */
    ruleAt?: number;
    width?: number;
    height?: number;
  }

  let { spans, from, to, ruleAt, width = 400, height = 300 }: Props = $props();

  const glucoseYMax = 400;

  // Minimal stub of ChartDataView: TemporaryTargetTrack reads only its spans.
  const engineStub = partialView({
    get displayTemporaryTargetSpans() {
      return spans;
    },
  });

  // With the basal and IOB tracks on, the glucose track maps into only part of
  // the y domain.
  const layout = $derived(
    computeTrackLayout(
      height,
      glucoseYMax,
      1,
      1,
      { basal: true, iob: true, cob: false },
      { pumpMode: false, override: false, profile: false, activity: false },
      0
    )
  );

  const ctx = appChartContext({
    get view() {
      return engineStub;
    },
    get layout() {
      return layout;
    },
  });
  setGlucoseChartContext(ctx);
</script>

<div
  class="h-(--harness-h) w-(--harness-w)"
  style:--harness-w="{width}px"
  style:--harness-h="{height}px"
>
  <Chart
    data={[]}
    x={(d: { time: Date }) => d.time}
    xScale={scaleTime()}
    xDomain={[from, to]}
    yDomain={[0, glucoseYMax]}
    padding={{ left: 0, right: 0, top: 0, bottom: 0 }}
  >
    <Svg>
      <TemporaryTargetTrack />
      {#if ruleAt != null}
        <g data-testid="reference-rule">
          <Rule y={layout.glucose.scale(ruleAt)} />
        </g>
      {/if}
    </Svg>
  </Chart>
</div>
