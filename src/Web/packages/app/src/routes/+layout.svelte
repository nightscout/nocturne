<script lang="ts">
  import "../app.css";
  import { onMount } from "svelte";
  import { afterNavigate } from "$app/navigation";
  import { page } from "$app/state";
  import { ModeWatcher } from "mode-watcher";
  import { illustrations } from "#lib/stores/illustrations.svelte.js";
  import NavigationProgress from "#lib/components/ui/NavigationProgress.svelte";
  import { Toaster } from "#lib/components/ui/sonner/index.js";
  import { setPreferencesContext } from "#lib/stores/appearance-store.svelte.js";
  import AlarmOverlays from "#lib/components/settings/alarm-preview/AlarmOverlays.svelte";
  import { confirmIdentity } from "#lib/components/auth/confirm-identity.svelte.js";
  import IdentityOfferDialog from "#lib/components/auth/IdentityOfferDialog.svelte";
  import LateSignInDialog from "#lib/components/auth/LateSignInDialog.svelte";
  import { lazyComponent } from "#lib/utils/lazy-component.svelte.js";
  import { createPageViewBeacon } from "#lib/telemetry/page-view-beacon.js";

  let { children, data } = $props();

  // Mounted here rather than in a group layout so the error page and the setup routes can open it.
  // A prompt whose chunk never loads is answered as not signed in, so the caller's promise settles
  // and the next request opens it again.
  const confirmIdentityDialog = lazyComponent(
    () => import("#lib/components/auth/ConfirmIdentityDialog.svelte"),
    { onGiveUp: () => confirmIdentity.settle(false) }
  );
  $effect(() => {
    if (confirmIdentity.open) confirmIdentityDialog.open = true;
  });

  setPreferencesContext(() => ({
    layers: data.displayPreferences ?? [],
    language: data.displayLanguage,
    regionEnergyUnits: data.regionEnergyUnits,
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

<!-- app.html runs its script, with the nonce (head-scripts.ts). -->
<ModeWatcher disableHeadScriptInjection />
<NavigationProgress />
<Toaster />

<AlarmOverlays />

{#if confirmIdentityDialog.component}
  <confirmIdentityDialog.component />
{/if}
<!-- Imported with the layout, not lazily: a stale chunk must not hide the codes held by lateSignIn. -->
<LateSignInDialog />
<IdentityOfferDialog offer={data.identityOffer} />

{@render children()}
