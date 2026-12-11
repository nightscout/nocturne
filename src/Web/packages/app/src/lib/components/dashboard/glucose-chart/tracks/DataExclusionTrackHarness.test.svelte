<script lang="ts">
  import { appChartContext } from "../app-chart-context.svelte";
  import { Chart, Svg } from "layerchart";
  import { scaleTime } from "d3-scale";
  import { DataExclusionTrack } from "@nocturne/charts";
  import { partialView, setGlucoseChartContext } from "@nocturne/charts";
  import { computeTrackLayout } from "@nocturne/charts/core";
  import type { DisplaySpan } from "@nocturne/charts";

  interface Props {
    spans: DisplaySpan[];
    from: Date;
    to: Date;
  }

  let { spans, from, to }: Props = $props();

  const width = 400;
  const height = 300;
  const glucoseYMax = 400;

  // Minimal stub of ChartDataView: DataExclusionTrack reads only its spans.
  const engineStub = partialView({
    get displayDataExclusionSpans() {
      return spans;
    },
  });

  const layout = computeTrackLayout(
    height,
    glucoseYMax,
    1,
    1,
    { basal: true, iob: true, cob: false },
    { pumpMode: false, override: false, profile: false, activity: false },
    0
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
      <DataExclusionTrack />
      <g
        data-testid="glucose-lane"
        data-top={layout.glucose.top}
        data-bottom={layout.glucose.bottom}
      ></g>
    </Svg>
  </Chart>
</div>
