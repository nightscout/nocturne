<script lang="ts">
  import WidgetCard from "./WidgetCard.svelte";
  import { NotAvailable } from "#lib/components/shared/index.js";
  import BatteryCharging from "@lucide/svelte/icons/battery-charging";
  import BatteryFull from "@lucide/svelte/icons/battery-full";
  import BatteryLow from "@lucide/svelte/icons/battery-low";
  import BatteryMedium from "@lucide/svelte/icons/battery-medium";
  import BatteryWarning from "@lucide/svelte/icons/battery-warning";
  import { onMount } from "svelte";
  import { relativeAge, time, typedPercent } from "#lib/utils/formatting.js";
  import { Now } from "#lib/hooks/now.svelte.js";
  import { serverTime } from "#lib/stores/server-clock.svelte.js";
  import { getRealtimeStore } from "#lib/stores/realtime-store.svelte.js";
  import { getCurrentBatteryStatus } from "#lib/api/generated/batteries.generated.remote.js";

  interface Props {
    /** Override lastUpdated from props instead of realtime store */
    lastUpdated?: number;
  }

  let { lastUpdated }: Props = $props();

  const realtimeStore = getRealtimeStore();
  const displayLastUpdated = $derived(lastUpdated ?? realtimeStore.lastUpdated);

  const refused = $derived(displayLastUpdated === null && realtimeStore.readRefused("glucose"));

  // `relativeAge` reads the clock once, so the age has to be re-derived on a tick
  // or it stays at whatever it said when the widget first rendered.
  const now = new Now();
  const age = $derived(
    relativeAge(displayLastUpdated, { now: serverTime(now.current), fallback: "Unknown" })
  );

  // Awaiting a remote query in the template reads the hydration cache during
  // hydration and throws hydratable_missing_but_required; creating the query in
  // onMount defers the fetch past hydration, as TddWidget does.
  let batteryStatusPromise = $state<ReturnType<typeof getCurrentBatteryStatus> | null>(null);
  onMount(() => {
    batteryStatusPromise = getCurrentBatteryStatus({ recentMinutes: 30 });
  });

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

{#if refused}
  <WidgetCard title="Last updated">
    <NotAvailable />
  </WidgetCard>
{:else if !batteryStatusPromise}
  <WidgetCard title="Last updated">
    <div class="text-2xl font-bold">
      {age}
    </div>
    <p class="text-xs text-muted-foreground">
      {time(displayLastUpdated)}
    </p>
  </WidgetCard>
{:else}
  {#await batteryStatusPromise}
    <WidgetCard title="Last updated">
      <div class="text-2xl font-bold">
        {age}
      </div>
      <p class="text-xs text-muted-foreground">
        {time(displayLastUpdated)}
      </p>
    </WidgetCard>
  {:then currentStatus}
    {@const hasDevices = currentStatus && Object.keys(currentStatus.devices ?? {}).length > 0}
    <WidgetCard title="Last updated">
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
            {currentStatus.min.battery != null
              ? typedPercent(currentStatus.min.battery)
              : currentStatus.display}
          </span>
        </div>
      {:else}
        <p class="text-xs text-muted-foreground">
          {time(displayLastUpdated)}
        </p>
      {/if}
    </WidgetCard>
  {:catch}
    <WidgetCard title="Last updated">
      <div class="text-2xl font-bold">
        {age}
      </div>
      <p class="text-xs text-muted-foreground">
        {time(displayLastUpdated)}
      </p>
    </WidgetCard>
  {/await}
{/if}
