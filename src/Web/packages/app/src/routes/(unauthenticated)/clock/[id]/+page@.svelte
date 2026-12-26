<script lang="ts">
  import { goto } from "$app/navigation";
  import { resolve } from "$app/paths";
  import { page } from "$app/state";
  import { satisfiesScope } from "#lib/authorization/scopes.js";
  import { onMount } from "svelte";
  import { Now } from "#lib/hooks/now.svelte.js";
  import { setClockGlucoseSource } from "#lib/stores/realtime-store.svelte.js";
  import { PublicClockStore } from "#lib/stores/public-clock-store.svelte.js";
  import { isFaceNotFound, MISSING_POLL_INTERVAL_MS } from "#lib/stores/clock-face-not-found.js";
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
    satisfiesScope(page.data.effectivePermissions ?? [], "sharing.manage")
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
    loadFace();
    return () => {
      disposed = true;
      if (loadTimer) clearTimeout(loadTimer);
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

  /** The wait before the first load of the face is tried again after a failure. */
  const LOAD_RETRY_MS = 10_000;

  let clockConfig = $state<ClockFaceConfig | null>(null);
  let loading = $state(true);
  let error = $state<string | null>(null);
  /** The first load failed for a reason other than the face not being found; it is tried again. */
  let loadFailed = $state(false);
  /** The API said the face does not exist when the page loaded; it is asked for again each minute. */
  let notFoundAtLoad = $state(false);
  let loadTimer: ReturnType<typeof setTimeout> | null = null;
  /** The page is gone: a read still in flight neither writes state nor schedules another try. */
  let disposed = false;

  /** A failed read stays in the query's cache, so a read after one asks the API again. */
  async function readFace(again: boolean) {
    const query = getClockFaceById(id);
    if (again) await query.refresh();
    return await query;
  }

  /**
   * Reads the face's layout until it answers. Only the API's own not-found answer shows that the
   * clock cannot be found; any other failure (a proxy, the network, a 5xx) is tried again soon.
   */
  function loadFace(again = false): void {
    if (!id || disposed) return;
    loadTimer = null;
    readFace(again)
      .then((clockFace) => {
        if (disposed) return;
        notFoundAtLoad = false;
        loadFailed = false;
        clockConfig = clockFace.config ?? null;
        if (!clockConfig) error = "This clock has no layout. Ask its owner to save it again.";
        loading = false;
      })
      .catch((err: unknown) => {
        if (disposed) return;
        notFoundAtLoad = isFaceNotFound(err);
        loadFailed = !notFoundAtLoad;
        if (loadFailed) console.error("Failed to load clock face:", err);
        loadTimer = setTimeout(
          () => loadFace(true),
          notFoundAtLoad ? MISSING_POLL_INTERVAL_MS : LOAD_RETRY_MS
        );
      });
  }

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
<svelte:body class:embed-transparent={embed} />

<svelte:window
  onpointerdown={reveal.pointerdown}
  onpointermove={reveal.pointermove}
  onkeydown={reveal.keydown}
/>

{#if notFoundAtLoad || clockStore.missing}
  <div
    class="fixed inset-0 flex flex-col items-center justify-center gap-4 bg-black p-6 text-center text-white"
    data-testid="clock-missing"
  >
    <ClockIcon class="size-12 text-white/30" />
    <p class="text-lg">This clock cannot be found.</p>
    <p class="max-w-md text-sm text-white/70">
      This screen tries again each minute. If the clock does not show again, ask the owner of the
      clock for a new link.
    </p>
  </div>
{:else if loading}
  <div class="fixed inset-0 flex flex-col items-center justify-center gap-4 bg-black text-white">
    <Loader2 class="size-12 animate-spin text-white/50" />
    {#if loadFailed}
      <p class="text-sm text-white/70" data-testid="clock-load-failed">
        The clock did not load. This screen tries again in 10 seconds.
      </p>
    {/if}
  </div>
{:else if error}
  <div class="fixed inset-0 flex flex-col items-center justify-center gap-4 bg-black text-white">
    <ClockIcon class="size-12 text-white/30" />
    <p class="text-lg">{error}</p>

    <Button variant="outline" onclick={() => goto(resolve("clock"))}>
      <ArrowLeft class="mr-2 size-4" />
      Back to Clock
    </Button>
  </div>
{:else if clockConfig}
  {#if !embed}
    <!-- Navigation overlay: shows on hover, or for a few seconds after a tap. -->
    <RevealableOverlay {reveal} data-testid="clock-nav">
      <Button variant="overlay" size="sm" onclick={() => goto(resolve("clock"))}>
        <ArrowLeft class="size-4" />Back
      </Button>

      <div class="flex flex-wrap items-center justify-end gap-2">
        <ClockScreenControls
          wakeLock={wakeLock.status}
          sound={sound.status}
          {showsAlerts}
          onSoundOn={() => void sound.enable()}
          onSoundOff={() => sound.disable()}
        />
        {#if demoMode}
          <Badge variant="overlay">Demo mode</Badge>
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
      onSeen={
        clockConfig.settings?.allowMarkSeen
          ? (excursionId) => clockStore.markSeen(excursionId)
          : undefined
      }
      onAcknowledge={
        clockConfig.settings?.allowAcknowledge
          ? (excursionId) => clockStore.acknowledge(excursionId)
          : undefined
      }
      onSnooze={
        clockConfig.settings?.allowSnooze
          ? (excursionId, minutes) => clockStore.snooze(excursionId, minutes)
          : undefined
      }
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
