<!--
  A clock face as a screen shows it, full screen: the face, and the time and the reading's age when
  the face asks for them or the reading is stale. The public clock and the editor's preview both
  show it, so the preview is the screen.
-->
<script lang="ts">
  import type { Snippet } from "svelte";
  import ClockIcon from "@lucide/svelte/icons/clock";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { Now } from "#lib/hooks/now.svelte.js";
  import { serverTime } from "#lib/stores/server-clock.svelte.js";
  import { getClockGlucoseSource } from "#lib/stores/realtime-store.svelte.js";
  import type { ClockFaceConfig } from "#lib/api/index.js";
  import ClockFaceRenderer from "./ClockFaceRenderer.svelte";
  import { formatClockTime } from "./clock-time.js";
  import { isClockReadingStale, readingAgeLabel } from "./staleness.js";

  interface Props {
    config: ClockFaceConfig;
    /** Drawn over the face, under the time and the reading's age. */
    children?: Snippet;
  }

  let { config, children }: Props = $props();

  const glucose = getClockGlucoseSource();

  // The reading's age, driven by this ticker so it advances while the CGM is silent.
  const clock = new Now(1000);
  const serverNow = $derived(serverTime(clock.current));

  const isStale = $derived(
    isClockReadingStale(config.settings?.staleMinutes, glucose.lastUpdated, serverNow)
  );
  const timeSince = $derived(
    glucose.lastUpdated === null ? "" : readingAgeLabel(glucose.lastUpdated, serverNow)
  );
  const clockTime = $derived(formatClockTime(new Date(clock.current), config.settings?.timeFormat));
  const showTime = $derived(config.settings?.alwaysShowTime || isStale);
  const screensaver = $derived(config.settings?.screensaverMode ?? false);
</script>

<div class="dark contents">
  <ClockFaceRenderer
    {config}
    {screensaver}
    announce
    class="fixed inset-0 h-screen w-screen transition-colors duration-500"
  />

  {@render children?.()}

  {#if !screensaver}
    {#if showTime}
      <div class="fixed bottom-20 left-1/2 z-20 -translate-x-1/2">
        <div class="flex items-center gap-2 text-2xl text-white/80">
          <ClockIcon class="size-6" />
          {clockTime}
        </div>
      </div>
    {/if}

    {#if isStale}
      <div class="fixed bottom-8 left-1/2 z-20 -translate-x-1/2">
        <Badge variant="overlay" size="lg">Data is {timeSince} old</Badge>
      </div>
    {/if}
  {/if}
</div>
