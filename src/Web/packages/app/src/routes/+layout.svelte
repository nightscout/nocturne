<script lang="ts">
  import "../app.css";
  import { onMount } from "svelte";
  import { afterNavigate } from "$app/navigation";
  import { page } from "$app/state";
  import { ModeWatcher } from "mode-watcher";
  import { illustrations } from "#lib/stores/illustrations.svelte.js";
  import NavigationProgress from "#lib/components/ui/NavigationProgress.svelte";
  import { Toaster } from "#lib/components/ui/sonner/index.js";
  import * as alarmState from "#lib/stores/alarm-state.svelte.js";
  import { setPreferencesContext } from "#lib/stores/appearance-store.svelte.js";
  import AlarmActiveView from "#lib/components/settings/alarm-preview/AlarmActiveView.svelte";
  import EmergencyOverlay from "#lib/components/settings/alarm-preview/EmergencyOverlay.svelte";
  import { confirmIdentity } from "#lib/components/auth/confirm-identity.svelte.js";
  import { lazyComponent } from "#lib/utils/lazy-component.svelte.js";
  import { createPageViewBeacon } from "#lib/telemetry/page-view-beacon.js";

  const activeAlarm = $derived(alarmState.getActiveAlarm());
  const alarmIsFlashing = $derived(alarmState.getIsFlashing());
  let isEmergencyView = $state(false);

  const showEmergencyButton = $derived(
    activeAlarm?.profile?.visual?.showEmergencyContacts ?? false
  );

  function handleAlarmDismiss() {
    alarmState.dismiss();
    isEmergencyView = false;
  }

  function handleAlarmSnooze(minutes?: number) {
    alarmState.snooze(minutes);
    isEmergencyView = false;
  }

  function handleEmergencyClick() {
    alarmState.dismiss();
    isEmergencyView = true;
  }

  let { children, data } = $props();

  // Mounted here rather than in a group layout so the error page and the setup routes can open it.
  const confirmIdentityDialog = lazyComponent(
    () => import("#lib/components/auth/ConfirmIdentityDialog.svelte"),
  );
  $effect(() => {
    if (confirmIdentity.open) confirmIdentityDialog.open = true;
  });

  setPreferencesContext(() => ({
    layers: data.displayPreferences ?? [],
    language: data.displayLanguage,
  }));

  // Top level, so the preference is in the library before any child mounts.
  illustrations.init();

  // Children mount first, so this marks the whole page live. Server-rendered markup looks the
  // same before it, but a click on it does nothing; a browser driver waits for this instead.
  onMount(() => {
    document.documentElement.dataset.hydrated = "";
  });

  // The wrapped host reaches no API but its public links, and its views are not counted.
  const pageViews = createPageViewBeacon();
  afterNavigate(({ to }) => {
    if (!data.isWrappedHost) pageViews.arrived(to?.route.id);
  });
  onMount(() => {
    if (!data.isWrappedHost) pageViews.arrived(page.route.id);
  });
</script>

<ModeWatcher />
<NavigationProgress />
<Toaster />

{#if isEmergencyView && activeAlarm?.profile}
  <EmergencyOverlay
    profile={activeAlarm.profile}
    enabledContacts={[]}
    onClose={() => (isEmergencyView = false)}
  />
{/if}

{#if activeAlarm && !(isEmergencyView && activeAlarm.profile)}
  <AlarmActiveView
    event={activeAlarm.event}
    profile={activeAlarm.profile}
    isFlashing={alarmIsFlashing}
    {showEmergencyButton}
    onSnooze={handleAlarmSnooze}
    onDismiss={handleAlarmDismiss}
    onEmergencyClick={handleEmergencyClick}
  />
{/if}

{#if confirmIdentityDialog.component}
  <confirmIdentityDialog.component />
{/if}

{@render children()}
