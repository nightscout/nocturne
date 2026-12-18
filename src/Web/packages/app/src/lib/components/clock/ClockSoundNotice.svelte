<!--
  What a person at a public clock must see without first showing the toolbar: that the sound must be
  turned on again, or that the sound that is on stops when the screen sleeps.
-->
<script lang="ts">
  import TriangleAlert from "@lucide/svelte/icons/triangle-alert";
  import Volume2 from "@lucide/svelte/icons/volume-2";
  import { Button } from "#lib/components/ui/button/index.js";
  import type { ScreenWakeLockStatus } from "#lib/utils/screen-wake-lock.svelte.js";
  import type { ClockSoundStatus } from "./clock-alarm-sound.svelte.js";

  interface Props {
    wakeLock: ScreenWakeLockStatus;
    sound: ClockSoundStatus;
    showsAlerts: boolean;
    onSoundOn: () => void;
  }

  let { wakeLock, sound, showsAlerts, onSoundOn }: Props = $props();

  /**
   * The browser lets go of the wake lock for a moment each time the page is hidden or the lock is
   * asked for again, so a wait warns only once it lasts this long.
   */
  const WAITING_WARNS_AFTER_MS = 5000;

  let waitedLong = $state(false);
  $effect(() => {
    if (wakeLock !== "waiting") {
      waitedLong = false;
      return;
    }
    const timer = setTimeout(() => (waitedLong = true), WAITING_WARNS_AFTER_MS);
    return () => clearTimeout(timer);
  });

  const lost = $derived(showsAlerts && (sound === "interrupted" || sound === "restore"));
  const sleeps = $derived(
    showsAlerts &&
      sound === "on" &&
      (wakeLock === "refused" ||
        wakeLock === "unsupported" ||
        (wakeLock === "waiting" && waitedLong))
  );
</script>

{#if lost || sleeps}
  <div
    class="fixed bottom-4 left-4 z-30 flex max-w-sm flex-col items-start gap-2 rounded-lg bg-black/80 p-3 text-sm text-white"
    role="status"
    data-testid="clock-sound-notice"
  >
    {#if lost}
      <p>
        {#if sound === "interrupted"}
          The browser stopped the sound on this screen.
        {:else}
          The sound on this screen was on before the page loaded again.
        {/if}
      </p>
      <Button size="sm" onclick={onSoundOn}>
        <Volume2 class="size-4" />
        Start the sound again
      </Button>
    {:else}
      <p class="flex items-start gap-2">
        <TriangleAlert class="mt-0.5 size-4 shrink-0" aria-hidden="true" />
        The screen can sleep. The sound stops when the screen sleeps.
      </p>
    {/if}
  </div>
{/if}
