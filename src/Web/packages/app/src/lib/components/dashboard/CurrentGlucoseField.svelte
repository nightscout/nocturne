<script lang="ts">
  import { onDestroy, type ComponentProps } from "svelte";
  import { getCurrentBatteryStatus } from "#lib/api/generated/batteries.generated.remote.js";
  import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
  import {
    displayedGlucose,
    isShownReadingStale,
  } from "#lib/stores/current-glucose-status.svelte.js";
  import { getRealtimeStore } from "#lib/stores/realtime-store.svelte.js";
  import { serverTime } from "#lib/stores/server-clock.svelte.js";
  import { glucoseFieldText } from "#lib/utils/glucose-field-text.svelte.js";
  import { glucoseReadingText } from "#lib/utils/glucose-reading-text.svelte.js";
  import GlucoseField from "./GlucoseField.svelte";
  import type { ChartJoin } from "./chart-join.svelte.js";
  import { uploaderBattery } from "./uploader-battery.js";

  interface Props extends Pick<ComponentProps<typeof GlucoseField>, "leading" | "class"> {
    /** Told what the field shows, for the line that leaves it. */
    join?: ChartJoin;
  }

  const { join, ...rest }: Props = $props();

  const realtimeStore = getRealtimeStore();
  const glucose = displayedGlucose(realtimeStore);
  const units = $derived(glucoseUnits.current);
  const stale = $derived(isShownReadingStale(realtimeStore, glucose));
  const disconnected = $derived(realtimeStore.connectionUnavailable);
  const battery = getCurrentBatteryStatus({ recentMinutes: 30 });

  const text = $derived(
    glucoseFieldText({
      glucose,
      units,
      loading: !realtimeStore.currentReadingLoaded && !glucose.readRefused,
      stale,
      disconnected,
      now: serverTime(realtimeStore.now),
      battery: uploaderBattery(battery.current),
    })
  );
  const tone = $derived(text.tone);
  const mills = $derived(glucose.mills);
  const owner = {};
  $effect.pre(() => {
    join?.show({ tone, mills }, owner);
  });
  onDestroy(() => join?.leave(owner));

  const announcement = $derived(
    glucoseReadingText(
      glucose,
      units,
      realtimeStore.currentReadingLoaded && !stale && !disconnected
    ).announcement
  );
</script>

<GlucoseField {text} {announcement} {...rest} />
