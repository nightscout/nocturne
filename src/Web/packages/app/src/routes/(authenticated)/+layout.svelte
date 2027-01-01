<script lang="ts">
  import { Key } from "@nocturne/ui/keys";
  import { createRealtimeStore } from "#lib/stores/realtime-store.svelte.js";
  import { BROWSER_SOCKET_TIMING } from "#lib/websocket/socket-options.js";
  import {
    displayedGlucose,
    keepSummaryFresh,
    keptSummary,
    isShownReadingStale,
  } from "#lib/stores/current-glucose-status.svelte.js";
  import { serverTime } from "#lib/stores/server-clock.svelte.js";
  import { relativeAge } from "#lib/utils/formatting.js";
  import { heldReadingOf } from "#lib/stores/first-reading.js";
  import { isNewDocument } from "#lib/utils/served-with-document.js";
  import { getGlucoseTileVariant } from "#lib/utils/glucose-status.js";
  import { createAuthStore } from "#lib/stores/auth-store.svelte.js";
  import { authInterceptorState } from "#lib/api/auth-interceptor.js";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
  import { onMount, onDestroy, type Snippet } from "svelte";
  import * as Sidebar from "#lib/components/ui/sidebar/index.js";
  import AppSidebar from "#lib/components/layout/AppSidebar.svelte";
  import MobileHeader from "#lib/components/layout/MobileHeader.svelte";
  import type { LayoutData } from "./$types";
  import { getTitleFaviconService } from "#lib/services/title-favicon-service.svelte.js";
  import {
    TITLE_FAVICON_STORAGE_KEY,
    loadTitleFaviconSettings,
    type TitleFaviconSettings,
  } from "#lib/components/settings/title-favicon-settings.js";
  import type { AlarmVisualSettings } from "#lib/api/index.js";
  import { browser, dev } from "$app/env";
  import { invalidate } from "$app/navigation";
  import { refreshOnVisible } from "#lib/utils/refresh-on-return.svelte.js";
  import { SHELL_DATA_KEY, SHELL_REVALIDATE_INTERVAL_MS } from "#lib/constants/shell-data.js";
  import { createShellRevalidator } from "#lib/utils/shell-session.js";
  import * as Card from "#lib/components/ui/card/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import AlertSurfaces from "#lib/components/alerts/AlertSurfaces.svelte";
  import { satisfiesScope } from "#lib/authorization/scopes.js";
  import { demoSubjectAccess } from "#lib/authorization/demo-subject.js";
  import DemoBanner from "#lib/components/layout/DemoBanner.svelte";
  import ServedAtGuard from "#lib/components/layout/ServedAtGuard.svelte";
  import InitialReadsPrefetch from "#lib/components/layout/InitialReadsPrefetch.svelte";
  import GuestBanner from "#lib/components/layout/GuestBanner.svelte";
  import BackupSignInPrompt from "#lib/components/layout/BackupSignInPrompt.svelte";
  import RelayDownBanner from "#lib/components/layout/RelayDownBanner.svelte";
  import RelayEndingBanner from "#lib/components/layout/RelayEndingBanner.svelte";
  import WrappedAnnouncement from "#lib/components/wrapped/entry/WrappedAnnouncement.svelte";
  import RecoveryEmailPrompt from "#lib/components/layout/RecoveryEmailPrompt.svelte";
  import ImportInBackgroundBanner from "#lib/components/migration/ImportInBackgroundBanner.svelte";
  import ImportInBackgroundNotice from "#lib/components/migration/ImportInBackgroundNotice.svelte";
  import { createImportWatcher } from "#lib/migration/background-import.svelte.js";
  import { MigrationJobState } from "#lib/api/index.js";
  import { toast } from "svelte-sonner";
  import { WELCOME_PARAM } from "#lib/components/members/welcome.js";
  import { page } from "$app/state";
  import { DashboardOnPhone } from "#lib/hooks/is-mobile.svelte.js";
  import { colorTheme } from "#lib/stores/appearance-store.svelte.js";
  import { lazyComponent } from "#lib/utils/lazy-component.svelte.js";
  import { warmEngineWhenDue } from "#lib/engine-warm.svelte.js";
  import { CoachMarkProvider, coachmark } from "@nocturne/coach";
  import "@nocturne/coach/theme.css";
  import "../../styles/coach-theme-overrides.css";
  import { createCoachMarkAdapter } from "#lib/coach-marks/adapter.js";
  import { createCoachRouter } from "#lib/coach-marks/router.js";
  import {
    GLUCOSE_READ_GATE,
    ONBOARDING_CORE_GATE,
    coachAudience,
    sequences,
  } from "#lib/coach-marks/sequences.js";
  import { coachFor, coachLabels } from "#lib/coach-marks/copy.svelte.js";
  import CoachParamHandler from "#lib/coach-marks/CoachParamHandler.svelte";
  import CoachTakeover from "#lib/coach-marks/CoachTakeover.svelte";
  import { createTakeoverQueue } from "#lib/takeovers/takeover-queue.svelte.js";
  import ChartPrintPatterns from "#lib/components/charts/print/ChartPrintPatterns.svelte";

  interface Props {
    data: LayoutData;
    children: Snippet;
  }

  const { data, children }: Props = $props();

  // WebSocket config - defaults, can be overridden in production. A share host has no realtime feed.
  // svelte-ignore state_referenced_locally
  const config = {
    url: typeof window !== "undefined" ? window.location.origin : "",
    shareHost: data.isShareHost === true,
    ...BROWSER_SOCKET_TIMING,
  };

  // A tenantless host leaves the tenant-scoped surfaces below unmounted; see
  // tenantless-navigation. Read once: the host cannot change without a fresh load.
  // svelte-ignore state_referenced_locally
  const tenantless: boolean = data.tenantless === true;

  const realtimeStore = createRealtimeStore(config);
  realtimeStore.readsLiveData = () => data.canViewRealtimeData;
  realtimeStore.limitedToOneDay = () => data.limitTo24Hours === true;
  // svelte-ignore state_referenced_locally
  if (data.canViewRealtimeData) {
    realtimeStore.firstReading ??= page.data.firstReading ?? null;
    realtimeStore.firstSummary ??= page.data.firstSummary ?? null;
    if (isNewDocument(page.data.servedAt))
      realtimeStore.heldReading ??= heldReadingOf(realtimeStore.firstSummary);
  }
  if (browser) realtimeStore.grantedScopes = () => data.effectivePermissions;
  // Started while this layout initialises, ahead of the page beneath it: effects run only once
  // the whole tree has hydrated, so the effect below would issue these reads a long task later.
  // svelte-ignore state_referenced_locally
  if (browser && data.canViewRealtimeData) realtimeStore.initialize();
  // The server refuses the summary to a share with none of these, so asking would only repeat the refusal.
  const shareSummaryScopes = ["glucose.read", "treatments.read", "devices.read"];
  const summaryServed = $derived(
    !data.isShareHost ||
      shareSummaryScopes.some((scope) => satisfiesScope(data.effectivePermissions, scope))
  );
  keepSummaryFresh(realtimeStore, () => data.canViewRealtimeData && summaryServed);
  // The document's summary is judged by this device's clock, which only a new document confirms, and
  // it must not return once the page has had its own.
  $effect(() => {
    if (keptSummary() || !data.canViewRealtimeData || !isNewDocument(page.data.servedAt))
      realtimeStore.firstSummary = null;
  });
  const authStore = createAuthStore(); // Initialize auth store in context
  refreshOnVisible(
    createShellRevalidator(
      () => data,
      () => void invalidate(SHELL_DATA_KEY)
    ),
    SHELL_REVALIDATE_INTERVAL_MS
  );

  // svelte-ignore state_referenced_locally
  let sessionSubjectId = data.user?.subjectId ?? null;
  $effect(() => {
    const subjectId = data.user?.subjectId ?? null;
    if (subjectId === sessionSubjectId) return;
    sessionSubjectId = subjectId;
    void authStore.loadSession();
  });

  // Suppress the auth interceptor's login redirect for a guest, whose limited scopes make some
  // endpoints refuse it. A public share viewer is exempt by its host.
  $effect(() => {
    authInterceptorState.setGuestSession(data.isGuestSession);
  });

  const commandPalette = lazyComponent(
    () => import("#lib/components/command-palette/CommandPalette.svelte")
  );
  // Kept once loaded: the greeting strips the marker it was loaded for.
  const joinWelcome = lazyComponent(() => import("#lib/components/members/JoinWelcome.svelte"));
  $effect(() => {
    if (!tenantless && page.url.searchParams.has(WELCOME_PARAM)) joinWelcome.open = true;
  });
  let bannerStripHeight = $state(0);

  const onPhone = new DashboardOnPhone(() => page.data.wideWindow);
  // On a phone the field of the dashboard is its header, with the menu button in it (+page.svelte).
  const fieldOnTop = $derived(
    page.route.id === "/(authenticated)" &&
      !tenantless &&
      colorTheme.current !== "nightscout" &&
      onPhone.current
  );
  /** The page did not render, and neither did its field. */
  let pageFailed = $state(false);

  const importWatcher = createImportWatcher({
    ended: (state, status) => {
      if (state === MigrationJobState.Completed && !status.hasFailures) {
        toast.success("The import from Nightscout is complete.");
      } else {
        toast.warning("The import from Nightscout did not import everything. See Settings.");
      }
    },
  });
  // svelte-ignore state_referenced_locally
  const watchesImport = !tenantless && !!data.user && !data.isGuestSession && !data.isDemo;
  onMount(() => (watchesImport ? importWatcher.start() : undefined));

  const audience = $derived(coachAudience(data));
  // The coach-mark endpoints keep marks per subject, and a guest or a share viewer has none.
  // svelte-ignore state_referenced_locally
  const coachMarkAdapter = createCoachMarkAdapter(tenantless || audience !== "member");
  const coachRouter = createCoachRouter();
  // A guest or a share viewer gets only its own short tour, so the queue is for members.
  // svelte-ignore state_referenced_locally
  const takeovers =
    !tenantless && audience === "member"
      ? createTakeoverQueue({ onboardingComplete: () => data.onboardingComplete === true })
      : undefined;

  // Title/Favicon service for dynamic updates
  const titleFaviconService = getTitleFaviconService();

  // Reactive settings state - reloads when localStorage changes
  let titleFaviconSettings = $state<TitleFaviconSettings>(loadTitleFaviconSettings());

  function handleCommandPaletteKeydown(e: KeyboardEvent) {
    if ((e.metaKey || e.ctrlKey) && e.key === Key.K) {
      e.preventDefault();
      commandPalette.open = !commandPalette.open;
    }
  }

  // Listen for storage changes to update settings in real-time
  function handleStorageChange(e: StorageEvent) {
    if (e.key === TITLE_FAVICON_STORAGE_KEY) {
      titleFaviconSettings = loadTitleFaviconSettings();
    }
  }

  // Initialize realtime and title/favicon services for users authorized to
  // view glucose data (authenticated with read permissions, or public site visitors).
  let realtimeRunning = false;
  $effect(() => {
    if (data.canViewRealtimeData) {
      realtimeRunning = true;
      realtimeStore.initialize();
      titleFaviconService.initialize();
    } else if (realtimeRunning) {
      realtimeRunning = false;
      realtimeStore.stop();
      titleFaviconService.destroy();
    }
  });

  onMount(() => {
    // Reload settings after hydration (SSR fix)
    titleFaviconSettings = loadTitleFaviconSettings();

    // Listen for localStorage changes (from settings page)
    if (browser) {
      window.addEventListener("storage", handleStorageChange);
      window.addEventListener("keydown", handleCommandPaletteKeydown);
    }
  });

  onDestroy(() => {
    realtimeStore.destroy();
    titleFaviconService.destroy();
    authStore.destroy();
    if (browser) {
      window.removeEventListener("storage", handleStorageChange);
      window.removeEventListener("keydown", handleCommandPaletteKeydown);
    }
  });

  warmEngineWhenDue({
    ready: () => !data.canViewRealtimeData || realtimeStore.currentReadingLoaded,
  });

  // Reactive updates when glucose changes or settings change
  const isDisconnected = $derived(realtimeStore.connectionUnavailable);
  const glucose = displayedGlucose(realtimeStore);
  const isStale = $derived(isShownReadingStale(realtimeStore, glucose));
  const readingAge = $derived(relativeAge(glucose.mills, { now: serverTime(realtimeStore.now) }));

  $effect(() => {
    // Determine if we should update
    const enabled = titleFaviconSettings.enabled;
    const bg = glucose.value;

    // Explicit dependencies for visual updates
    const title = readingAge;
    const delta = glucose.bgDelta;
    const dir = glucose.direction;
    const variant = getGlucoseTileVariant(glucose.status);
    const side = glucose.outsideSensorRange;

    if (enabled && (bg !== null || realtimeStore.currentReadingLoaded)) {
      titleFaviconService.update(
        bg,
        dir,
        delta,
        titleFaviconSettings,
        variant,
        isDisconnected,
        isStale,
        title,
        side
      );
    }
  });

  const alarmVisual: AlarmVisualSettings = {
    screenFlash: true,
    flashColor: "",
    flashIntervalMs: 1000,
    persistentBanner: true,
    wakeScreen: true,
    showEmergencyContacts: false,
  };

  $effect(() => {
    if (glucose.value === null) {
      titleFaviconService.stopFlashing();
    } else if (titleFaviconSettings.enabled && titleFaviconSettings.flashOnAlarm) {
      titleFaviconService.syncAlarmFlash(glucose.status, alarmVisual);
    }
  });
</script>

<ServedAtGuard servedAt={page.data.servedAt} />
<InitialReadsPrefetch enabled={data.canViewRealtimeData} />

<CoachMarkProvider
  adapter={coachMarkAdapter}
  labels={coachLabels()}
  {sequences}
  {audience}
  gates={{
    [ONBOARDING_CORE_GATE]: data.onboardingComplete,
    [GLUCOSE_READ_GATE]: satisfiesScope(data.effectivePermissions, "glucose.read"),
  }}
  router={coachRouter}
>
  <CoachParamHandler />
  {#if takeovers}
    <CoachTakeover />
  {/if}
  <ChartPrintPatterns />
  <!-- Focuses the main element without adding #main-content to the URL, which a copied link would carry. -->
  <a
    href="#main-content"
    onclick={(event) => {
      const main = document.getElementById("main-content");
      if (!main) return;
      event.preventDefault();
      main.focus();
    }}
    class="sr-only focus:not-sr-only focus:fixed focus:top-2 focus:left-2 focus:z-100 focus:rounded-md focus:bg-background focus:px-4 focus:py-2 focus:text-sm focus:font-medium focus:shadow-sm focus:ring-2 focus:ring-ring focus:outline-none print:hidden"
  >
    Skip to main content
  </a>
  <Sidebar.Provider open={data.sidebarOpen}>
    <AppSidebar
      user={data.user}
      isPlatformAdmin={data.isPlatformAdmin}
      isPlatformAccessGrant={data.isPlatformAccessGrant}
      isGuestSession={data.isGuestSession}
      currentSlug={data.tenantSlug}
      baseDomain={data.baseDomain}
      tenantless={data.tenantless}
      tenantTargets={data.tenantTargets}
    />
    <!-- --app-alert-top is the lower edge of the visible MobileHeader on a phone, where the banner
         strip scrolls away, and of the banner strip from md. The alert bar pins to it
         (followAlertBar), and the glucose bar of the dashboard to --app-chrome-top, the lower edge
         of the alert bar (followScroll). --app-sticky-top is the top of the usable viewport below
         all of them; page-level sticky bars pin to it with the header's 300ms transition. -->
    <Sidebar.Inset
      class="min-w-0 [--app-alert-top:var(--mobile-header-offset,0px)] [--app-chrome-top:calc(var(--app-alert-top)+var(--alert-bar-height,0px))] [--app-sticky-top:calc(var(--app-chrome-top)+var(--glucose-bar-height,0px))] md:[--app-alert-top:var(--app-banner-height)]"
      style="--app-banner-height: {bannerStripHeight}px"
    >
      {#if !fieldOnTop || pageFailed}
        <MobileHeader />
      {/if}
      <div class="@container z-40 md:sticky md:top-0" bind:offsetHeight={bannerStripHeight}>
        {#if data.isDemo}
          <DemoBanner
            persona={demoSubjectAccess(data).persona ?? "personal"}
            nextResetAt={data.nextResetAt}
            nextVisitorResetAt={data.nextVisitorResetAt}
            canSwitch={data.demoKind !== "person"}
          />
        {/if}
        {#if data.isGuestSession && data.guestExpiresAt}
          <div {@attach coachmark(coachFor("guest-tour.access"))}>
            <GuestBanner expiresAt={data.guestExpiresAt} />
          </div>
        {/if}
        {#if !tenantless && data.user && !data.isGuestSession && !data.isDemo}
          <RelayDownBanner status={data.relayAlertStatus} />
          <RelayEndingBanner notice={data.relayNotice} />
          <BackupSignInPrompt show={data.showBackupSignInPrompt} />
          <RecoveryEmailPrompt
            show={data.showRecoveryEmailPrompt}
            hasAddress={data.recoveryEmailHasAddress}
          />
        {/if}
        {#if watchesImport}
          <ImportInBackgroundBanner watcher={importWatcher} />
        {/if}
      </div>
      {#if watchesImport}
        <ImportInBackgroundNotice watcher={importWatcher} />
      {/if}
      {#if !tenantless}
        {#if satisfiesScope(data.effectivePermissions ?? [], "alerts.read")}
          <AlertSurfaces belowHeader={!fieldOnTop} />
        {/if}
      {/if}
      {#if !tenantless && data.user && !data.isGuestSession && !data.isDemo}
        <WrappedAnnouncement
          allowed={satisfiesScope(data.effectivePermissions ?? [], "reports.read")}
          importing={watchesImport && importWatcher.following}
        />
      {/if}
      <main
        id="main-content"
        tabindex="-1"
        class="@container/main flex-1 overflow-x-clip focus:outline-none"
      >
        {#if joinWelcome.component}
          <joinWelcome.component />
        {/if}
        <svelte:boundary onerror={() => (pageFailed = true)}>
          {@render children()}

          {#snippet failed(e, reset)}
            {@const message =
              e instanceof Error
                ? e.message
                : typeof e === "string"
                  ? e
                  : remoteErrorMessage(e, "An unexpected error occurred")}
            {@const stack = dev && e instanceof Error ? e.stack : undefined}
            <Card.Root class="mx-auto mt-10 max-w-2xl">
              <Card.Header>
                <Card.Title>An error occurred</Card.Title>
              </Card.Header>
              <Card.Content class="space-y-4">
                <p class="text-destructive">{message}</p>
                {#if stack}
                  <pre
                    class="max-h-48 overflow-auto rounded bg-muted p-3 text-xs text-muted-foreground"
                    >{stack}</pre>
                {/if}
                <div class="flex gap-2">
                  <Button
                    variant="outline"
                    onclick={() => {
                      pageFailed = false;
                      reset();
                    }}
                  >
                    Retry
                  </Button>
                  <Button variant="ghost" href="/">Go home</Button>
                </div>
              </Card.Content>
            </Card.Root>
          {/snippet}
        </svelte:boundary>
      </main>
    </Sidebar.Inset>
  </Sidebar.Provider>
  {#if commandPalette.component}
    <commandPalette.component bind:open={commandPalette.open} {tenantless} />
  {/if}
</CoachMarkProvider>
