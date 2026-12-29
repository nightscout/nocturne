<script lang="ts">
  import { Chart, Svg } from "layerchart";
  import { scaleTime } from "d3-scale";
  import { DeviceEventMarkers, partialView, setGlucoseChartContext } from "@nocturne/charts";
  import type { DeviceEventMarkerData } from "@nocturne/charts";
  import { computeTrackLayout } from "@nocturne/charts/core";
  import { appChartContext } from "../app-chart-context.svelte";

  interface Props {
    markers: DeviceEventMarkerData[];
    onMarkerClick?: (recordId: string) => void;
  }

  let { markers, onMarkerClick }: Props = $props();

  const from = new Date("2026-01-01T00:00:00Z");
  const to = new Date("2026-01-01T01:00:00Z");
  const height = 400;

  const view = partialView({
    get deviceEventMarkers() {
      return markers;
    },
    medianGlucose: 120,
  });
  const layout = computeTrackLayout(
    height,
    400,
    0,
    1,
    { basal: false, iob: false, cob: false },
    { pumpMode: false, override: false, profile: false, activity: false },
    0
  );
  setGlucoseChartContext(
    appChartContext({
      get view() {
        return view;
      },
      get layout() {
        return layout;
      },
    })
  );
</script>

<div class="h-100 w-200">
  <Chart
    data={markers}
    x={(d: DeviceEventMarkerData) => d.time}
    y={() => 0}
    xScale={scaleTime()}
    xDomain={[from, to]}
    yDomain={[0, 400]}
    padding={{ left: 0, right: 0, top: 0, bottom: 0 }}
  >
    <Svg>
      <DeviceEventMarkers {onMarkerClick} />
    </Svg>
  </Chart>
</div>
