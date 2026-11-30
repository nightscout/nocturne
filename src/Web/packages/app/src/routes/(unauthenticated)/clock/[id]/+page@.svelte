<script lang="ts">
  import { browser } from "$app/env";
  import { goto } from "$app/navigation";
  import { resolve } from "$app/paths";
  import { page } from "$app/state";
  import { satisfiesScope } from "#lib/authorization/scopes.js";
  import { onMount } from "svelte";
  import { Now } from "#lib/hooks/now.svelte.js";
  import { setClockGlucoseSource } from "#lib/stores/realtime-store.svelte.js";
  import { PublicClockStore } from "#lib/stores/public-clock-store.svelte.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import Settings from "@lucide/svelte/icons/settings";
  import ArrowLeft from "@lucide/svelte/icons/arrow-left";
  import ClockIcon from "@lucide/svelte/icons/clock";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import RevealableOverlay from "#lib/components/shared/RevealableOverlay.svelte";
  import { createOverlayReveal } from "#lib/utils/overlay-reveal.svelte.js";
  import ClockScreen from "#lib/components/clock/ClockScreen.svelte";
  import { setClockFaceDataSource } from "#lib/components/clock/clock-face-data.svelte.js";
  import ClockAlertBand from "#lib/components/clock/ClockAlertBand.svelte";
  import ClockScreenControls from "#lib/components/clock/ClockScreenControls.svelte";
  import ClockSoundNotice from "#lib/components/clock/ClockSoundNotice.svelte";
  import { ClockAlarmSound } from "#lib/components/clock/clock-alarm-sound.svelte.js";
  import { ScreenWakeLock } from "#lib/utils/screen-wake-lock.svelte.js";
  import type { ClockFaceConfig } from "#lib/api/index.js";
  import { getById as getClockFaceById } from "#lib/api/generated/clockFaces.generated.remote.js";

  // The route param identifies the clock and is the capability for its glucose.
  const id = page.params.id ?? "";

  const canManage = $derived(
    satisfiesScope(page.data.effectivePermissions ?? [], "sharing.manage"),
  );

  // `?embed=1` hosts this page inside the desktop companion's floating window, where the in-app
  // navigation (which links back to the authenticated /clock area) doesn't apply.
  const embed = $derived(page.url.searchParams.get("embed") === "1");

  // This is the anonymous public view: there is no realtime store in context here.
  // Poll the capability-scoped, glucose-only endpoint and expose it to
  // ClockFaceRenderer via the shared ClockGlucoseSource context.
  const clockStore = new PublicClockStore(id);
  setClockGlucoseSource(clockStore);
  setClockFaceDataSource(clockStore);

  const wakeLock = new ScreenWakeLock();
  const sound = new ClockAlarmSound();

  onMount(() => {
    clockStore.start();
    return () => {
      clockStore.stop();
      sound.stop();
    };
  });

  // A clock that cannot be found has no alarms, so nothing sounds.
  $effect(() => {
    sound.update(clockStore.alerts);
  });

  // A clock that cannot be found shows nothing, so the screen may sleep until the face answers again.
  $effect(() => {
    if (clockStore.missing) return;
    wakeLock.start();
    return () => wakeLock.stop();
  });

  const demoMode = $derived(clockStore.demoMode);

  // Clock face config (loaded from API)
  let clockConfig = $state<ClockFaceConfig | null>(null);
  let loading = $state(true);
  let error = $state<string | null>(null);

  // Load clock face config from API
  $effect(() => {
    if (!browser || !id) return;

    loading = true;
    error = null;

    getClockFaceById(id)
      .then((clockFace) => {
        clockConfig = clockFace.config ?? null;
        if (!clockConfig) {
          error = "Clock face has no configuration";
        }
      })
      .catch((err) => {
        console.error("Failed to load clock face:", err);
        error = "Clock face not found";
      })
      .finally(() => {
        loading = false;
      });
  });

  const clock = new Now(1000);
  const currentTime = $derived(new Date(clock.current));

  const reveal = createOverlayReveal();

  const showsAlerts = $derived(clockConfig?.settings?.showAlerts ?? false);
  $effect(() => {
    clockStore.watchAlerts(showsAlerts);
  });

  $effect(() => {
    clockStore.watchFace(clockConfig);
  });
</script>

<svelte:head>
  <title>Clock - Nocturne</title>
</svelte:head>

<!-- In the companion's transparent overlay window (`?embed=1`), clear the page background so the
     desktop shows through behind the clock face. -->
<svelte:body class:embed-transparent={embed}></svelte:body>

<svelte:window
  onpointerdown={reveal.pointerdown}
  onpointermove={reveal.pointermove}
  onkeydown={reveal.keydown}
></svelte:window>

{#if loading}
  <div class="fixed inset-0 flex items-center justify-center bg-black">
    <Loader2 class="size-12 animate-spin text-white/50" />
  </div>
{:else if error}
  <div class="fixed inset-0 flex flex-col items-center justify-center gap-4 bg-black text-white">
    <ClockIcon class="size-12 text-white/30" />
    <p class="text-lg">{error}</p>

    <Button
      variant="outline"
      onclick={() => goto(resolve('clock'))}
    >
      <ArrowLeft class="mr-2 size-4" />
      Back to clock faces
    </Button>
  </div>
{:else if clockStore.missing}
  <div class="fixed inset-0 flex flex-col items-center justify-center gap-4 bg-black p-6 text-center text-white" data-testid="clock-missing">
    <ClockIcon class="size-12 text-white/30" />
    <p class="text-lg">This clock cannot be found.</p>
    <p class="max-w-md text-sm text-white/70">
      This screen tries again each minute. If the clock does not show again, ask the owner of the
      clock for a new link.
    </p>
  </div>
{:else if clockConfig}
  {#if !embed}
  <!-- Navigation overlay: shows on hover, or for a few seconds after a tap. -->
  <RevealableOverlay {reveal} data-testid="clock-nav">
      <Button
        variant="overlay"
        size="sm"
        onclick={() => goto(resolve('clock'))}
      ><ArrowLeft class="size-4" />Back</Button>

      <div class="flex flex-wrap items-center justify-end gap-2">
        <ClockScreenControls
          wakeLock={wakeLock.status}
          sound={sound.status}
          {showsAlerts}
          onSoundOn={() => void sound.enable()}
          onSoundOff={() => sound.disable()}
        />
        {#if demoMode}
        <Badge variant="overlay">
          Demo mode
        </Badge>
        {/if}
        {#if canManage}
          <Button
            variant="overlay"
            size="sm"
            onclick={() => goto(resolve("/(authenticated)/clock/config/[id]", { id }))}
        >
          <Settings class="size-4" />
          Edit
        </Button>
        {/if}
      </div>
    </RevealableOverlay>
  {/if}

  <!-- The companion's overlay window takes no presses, so it shows no sound controls. -->
  {#if !embed}
    <ClockSoundNotice
      wakeLock={wakeLock.status}
      sound={sound.status}
      {showsAlerts}
      onSoundOn={() => void sound.enable()}
    />
  {/if}

  <ClockScreen config={clockConfig}>
    <ClockAlertBand
      alerts={clockStore.alerts}
      now={currentTime.getTime()}
      onSeen={clockConfig.settings?.allowMarkSeen
        ? (excursionId) => clockStore.markSeen(excursionId)
        : undefined}
      onAcknowledge={clockConfig.settings?.allowAcknowledge
        ? (excursionId) => clockStore.acknowledge(excursionId)
        : undefined}
      onSnooze={clockConfig.settings?.allowSnooze
        ? (excursionId, minutes) => clockStore.snooze(excursionId, minutes)
        : undefined}
    />
  </ClockScreen>
{/if}

<style>
  /* A full-screen clock display never scrolls, in any mode. */
  :global(html),
  :global(body) {
    overflow: hidden;
  }

  /* Embed-only (class toggled on <body> above): let the desktop show through the companion's
     transparent overlay window. Unlayered, so it beats the `@layer base` body background. */
  :global(body.embed-transparent) {
    background: transparent;
  }
</style>
