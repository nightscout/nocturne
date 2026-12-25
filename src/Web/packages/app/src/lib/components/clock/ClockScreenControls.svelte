<!--
  What the device showing a public clock does for the room: whether it keeps its screen on, and the
  sound it plays for an alarm, which a person at the device turns on. It sits in the clock's toolbar;
  `ClockSoundNotice` says what must not wait for the toolbar.
-->
<script lang="ts">
  import Sun from "@lucide/svelte/icons/sun";
  import MoonStar from "@lucide/svelte/icons/moon-star";
  import Volume2 from "@lucide/svelte/icons/volume-2";
  import VolumeOff from "@lucide/svelte/icons/volume-off";
  import { Button } from "#lib/components/ui/button/index.js";
  import type { ScreenWakeLockStatus } from "#lib/utils/screen-wake-lock.svelte.js";
  import type { ClockSoundStatus } from "./clock-alarm-sound.svelte.js";

  interface Props {
    wakeLock: ScreenWakeLockStatus;
    sound: ClockSoundStatus;
    /** Whether the face shows alarms; a face that does not has no sound to offer. */
    showsAlerts: boolean;
    onSoundOn: () => void;
    onSoundOff: () => void;
  }

  let { wakeLock, sound, showsAlerts, onSoundOn, onSoundOff }: Props = $props();
</script>

<div class="flex flex-wrap items-center justify-end gap-2 text-white">
  {#if wakeLock === "held"}
    <span
      class="inline-flex rounded bg-black/80 px-2 py-1 items-center gap-1.5 text-sm text-white/80"
      data-testid="clock-wake-lock"
      data-state={wakeLock}
    >
      <Sun class="size-4" aria-hidden="true" />
      Screen stays on
    </span>
  {:else}
    <span
      class="inline-flex rounded bg-black/80 px-2 py-1 max-w-xs items-start gap-1.5 text-sm text-white/80"
      data-testid="clock-wake-lock"
      data-state={wakeLock}
    >
      <MoonStar class="mt-0.5 size-4 shrink-0" aria-hidden="true" />
      <span>
        Screen can sleep.
        {#if wakeLock === "unsupported"}
          This browser cannot keep the screen on.
        {:else if wakeLock === "refused"}
          The browser did not let the clock keep the screen on.
        {/if}
        Set the sleep time on this device.
      </span>
    </span>
  {/if}

  {#if showsAlerts}
    {#if sound === "unavailable"}
      <span
        class="rounded bg-black/80 px-2 py-1 text-sm text-white/80"
        data-testid="clock-sound-unavailable"
      >
        The browser did not start the sound.
      </span>
      <Button variant="overlay" size="sm" onclick={onSoundOn}>
        <Volume2 class="size-4" />
        Try again
      </Button>
    {:else}
      <div class="flex flex-col items-end gap-1">
        <Button
          variant="overlay"
          size="sm"
          aria-pressed={sound === "on"}
          aria-describedby="clock-sound-limits"
          onclick={() => (sound === "on" ? onSoundOff() : onSoundOn())}
        >
          {#if sound === "on"}
            <Volume2 class="size-4" />
          {:else}
            <VolumeOff class="size-4" />
          {/if}
          Sound on this screen
          <span class="text-white/60" aria-hidden="true">{sound === "on" ? "On" : "Off"}</span>
        </Button>
        <span id="clock-sound-limits" class="rounded bg-black/80 px-2 py-1 text-xs text-white/70">
          Sound plays only while this page is open and the screen is on.
        </span>
      </div>
    {/if}
  {/if}
</div>
