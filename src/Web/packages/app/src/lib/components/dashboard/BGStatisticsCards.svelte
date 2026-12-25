<script lang="ts">
  import { Card, CardContent, CardHeader, CardTitle } from "#lib/components/ui/card/index.js";
  import BatteryCharging from "@lucide/svelte/icons/battery-charging";
  import BatteryFull from "@lucide/svelte/icons/battery-full";
  import BatteryLow from "@lucide/svelte/icons/battery-low";
  import BatteryMedium from "@lucide/svelte/icons/battery-medium";
  import BatteryWarning from "@lucide/svelte/icons/battery-warning";
  import Zap from "@lucide/svelte/icons/zap";
  import { Now } from "#lib/hooks/now.svelte.js";
  import { formatGlucoseDelta, getUnitLabel, relativeAge, time } from "#lib/utils/formatting.js";
  import { serverTime } from "#lib/stores/server-clock.svelte.js";
  import { getRealtimeStore } from "#lib/stores/realtime-store.svelte.js";
  import { currentGlucoseChange } from "#lib/stores/current-glucose-status.svelte.js";
  import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
  import WebSocketStatus from "#lib/components/WebSocketStatus.svelte";
  import { getCurrentBatteryStatus } from "#lib/api/generated/batteries.generated.remote.js";

  let {
    bgDelta,
    lastUpdated,
    showWebSocketStatus = true,
  }: {
    bgDelta?: number;
    lastUpdated?: number;
    showWebSocketStatus?: boolean;
  } = $props();

  const realtimeStore = getRealtimeStore();

  // Use realtime store values as fallback when props not provided
  const rawBgDelta = $derived(bgDelta ?? currentGlucoseChange(realtimeStore.currentEntry));
  const units = $derived(glucoseUnits.current);
  const displayBgDelta = $derived(formatGlucoseDelta(rawBgDelta, units));
  const unitLabel = $derived(getUnitLabel(units));
  const displayLastUpdated = $derived(lastUpdated ?? realtimeStore.lastUpdated);

  // `relativeAge` reads the clock once; re-derive it on a tick so the age
  // on screen keeps up with the reading it describes.
  const now = new Now();
  const age = $derived(
    relativeAge(displayLastUpdated, { now: serverTime(now.current), fallback: "Unknown" })
  );

  // Battery data
  const batteryStatusPromise = $derived(getCurrentBatteryStatus({ recentMinutes: 30 }));

  // Get battery icon component based on level
  function getBatteryIconComponent(level: number | undefined) {
    if (!level) return BatteryWarning;
    if (level >= 95) return BatteryFull;
    if (level >= 50) return BatteryMedium;
    if (level >= 25) return BatteryLow;
    return BatteryWarning;
  }

  // Extract device name from URI
  function extractDeviceName(device: string | undefined): string {
    if (!device) return "Unknown";
    if (device.includes("://")) {
      return device.split("://")[1] || device;
    }
    return device;
  }
</script>

<div class="@container">
  <div class="grid grid-cols-1 @lg:grid-cols-3 gap-4">
    <Card>
      <CardHeader class="pb-2">
        <CardTitle class="text-sm font-medium">BG delta</CardTitle>
      </CardHeader>
      <CardContent>
        <div class="text-2xl font-bold">
          {displayBgDelta}
        </div>
        <p class="text-xs text-muted-foreground">{unitLabel}</p>
      </CardContent>
    </Card>

    <!-- Last Updated Card with Battery Info -->
    {#await batteryStatusPromise}
      <Card>
        <CardHeader class="pb-2">
          <CardTitle class="text-sm font-medium">Last updated</CardTitle>
        </CardHeader>
        <CardContent>
          <div class="text-2xl font-bold">
            {age}
          </div>
          <p class="text-xs text-muted-foreground">
            {time(displayLastUpdated)}
          </p>
        </CardContent>
      </Card>
    {:then currentStatus}
      {@const hasDevices = currentStatus && Object.keys(currentStatus.devices ?? {}).length > 0}
      <Card>
        <CardHeader class="pb-2">
          <CardTitle class="text-sm font-medium">Last updated</CardTitle>
        </CardHeader>
        <CardContent>
          <div class="text-2xl font-bold">
            {age}
          </div>
          {#if hasDevices && currentStatus?.min}
            <div class="flex items-center gap-2 mt-1">
              <span class="text-xs text-muted-foreground">
                {extractDeviceName(currentStatus.min.device)}
              </span>
              <span
                class="inline-flex items-center gap-1 px-1.5 py-0.5 rounded-full text-xs font-medium {currentStatus.status ===
                'urgent'
                  ? 'bg-destructive/20 text-destructive'
                  : currentStatus.status === 'warn'
                    ? 'bg-warning/20 text-warning'
                    : 'bg-success/20 text-success'}"
              >
                {#if currentStatus.min.isCharging}
                  <BatteryCharging class="h-3 w-3" />
                {:else}
                  {@const IconComponent = getBatteryIconComponent(currentStatus.level)}
                  <IconComponent class="h-3 w-3" />
                {/if}
                {currentStatus.display}
                {#if currentStatus.min.isCharging}
                  <Zap class="h-3 w-3" />
                {/if}
              </span>
            </div>
          {:else}
            <p class="text-xs text-muted-foreground">
              {time(displayLastUpdated)}
            </p>
          {/if}
        </CardContent>
      </Card>
    {:catch}
      <Card>
        <CardHeader class="pb-2">
          <CardTitle class="text-sm font-medium">Last updated</CardTitle>
        </CardHeader>
        <CardContent>
          <div class="text-2xl font-bold">
            {age}
          </div>
          <p class="text-xs text-muted-foreground">
            {time(displayLastUpdated)}
          </p>
        </CardContent>
      </Card>
    {/await}

    {#if showWebSocketStatus}
      <WebSocketStatus />
    {/if}
  </div>
</div>
