<script lang="ts">
  import { DeviceEventMarker } from "@nocturne/charts";
  import { setGlucoseChartContext } from "@nocturne/charts";
  import type { GlucoseChartContext } from "@nocturne/charts";
  import { DeviceEventType, type LegacyConsumableKind } from "#lib/api/index.js";

  interface Props {
    isInferred?: boolean;
    renewal?: LegacyConsumableKind;
  }

  let { isInferred, renewal }: Props = $props();

  // The marker reads only `printing` off the chart context.
  setGlucoseChartContext({ printing: false } as GlucoseChartContext);
</script>

<svg width="100" height="100">
  <DeviceEventMarker
    time={new Date(0)}
    xPos={50}
    yPos={50}
    eventType={DeviceEventType.SensorStart}
    color="var(--chart-device-event)"
    {isInferred}
    {renewal}
  />
</svg>
