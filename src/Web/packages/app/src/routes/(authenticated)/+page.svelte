<script lang="ts">
  import { onMount } from "svelte";
  import {
    CurrentBGDisplay,
    GlucoseChartCard,
    RecentEntriesCard,
    RecentTreatmentsCard,
    WidgetGrid,
  } from "#lib/components/dashboard/index.js";
  import {
    endsWithCurrentGlucose,
    showsCurrentGlucoseWidget,
    widgetsBesideCurrentGlucose,
  } from "#lib/components/dashboard/top-widget-ids.js";
  import DashboardGlucoseField from "#lib/components/dashboard/DashboardGlucoseField.svelte";
  import { ChartJoin } from "#lib/components/dashboard/chart-join.svelte.js";
  import ReadingLine from "#lib/components/dashboard/ReadingLine.svelte";
  import { PrintMode } from "#lib/components/charts/print/print-mode.svelte.js";
  import { IsMobile } from "#lib/hooks/is-mobile.svelte.js";
  import { getUiSettings } from "#lib/api/ui-settings.remote.js";
  import {
    colorTheme,
    dashboardTopWidgets,
    glucoseChartLookback,
  } from "#lib/stores/appearance-store.svelte.js";
  import * as Sidebar from "#lib/components/ui/sidebar/index.js";
  import { WidgetId } from "@nocturne/api-client";
  import { isMainSectionEnabled, showsPredictions } from "#lib/types/dashboard-widgets.js";
  import { coachmark } from "@nocturne/coach";
  import { coachFor } from "#lib/coach-marks/copy.svelte.js";
  import PrimaryCgmNotice from "#lib/components/dashboard/PrimaryCgmNotice.svelte";
  import HistoryLimitNotice from "#lib/components/layout/HistoryLimitNotice.svelte";
  import FirstReadingChartArea from "#lib/components/dashboard/first-reading/FirstReadingChartArea.svelte";
  import SetupStrip from "#lib/components/setup-hub/SetupStrip.svelte";
  import WrappedEntryCard from "#lib/components/wrapped/entry/WrappedEntryCard.svelte";
  import LogEventButton from "#lib/components/entries/LogEventButton.svelte";
  import { chartRefused } from "#lib/authorization/chart-data.js";
  import { satisfiesScope } from "#lib/authorization/scopes.js";
  import { canLogEvents } from "#lib/components/entries/can-log-events.js";
  import { tryGetRealtimeStore } from "#lib/stores/realtime-store.svelte.js";
  import { arrivesWithDocument } from "#lib/utils/served-with-document.js";
  import type { PageData } from "./$types";

  const { data }: { data: PageData } = $props();

  // svelte-ignore state_referenced_locally
  const uiSettingsQuery = data.tenantless ? null : getUiSettings();
  // The server's answer stands in until the query's own lands, so the chart is drawn once, as it stays.
  const uiSettings = $derived(uiSettingsQuery?.current ?? data.initialUiSettings ?? undefined);
  const featureSettings = $derived(uiSettings?.features);
  const realtimeStore = tryGetRealtimeStore();

  // Chart data the document did not wait for arrives behind it.
  let arrived = $state.raw<{
    pending: PageData["streamedChartData"];
    chartData: PageData["initialChartData"];
  }>();
  $effect(() => {
    const pending = data.streamedChartData;
    if (!pending) return;
    void arrivesWithDocument(pending, data.pulse).then((chartData) => {
      if (pending === data.streamedChartData) arrived = { pending, chartData };
    });
  });
  const chartPending = $derived(
    !!data.streamedChartData && arrived?.pending !== data.streamedChartData
  );
  const initialChartData = $derived(
    data.initialChartData ?? (chartPending ? null : (arrived?.chartData ?? null))
  );

  // Whether we already know this instance has data: server-loaded recent glucose,
  // or anything the realtime feed has surfaced (a live value, or its initial
  // undated most-recent fetch). When it does, the chart renders directly and the
  // first-reading check never runs; only an instance with nothing on hand pays
  // for it.
  const hasInitialGlucose = $derived((initialChartData?.glucoseData?.length ?? 0) > 0);
  const hasRecentHistory = $derived(realtimeStore?.entries.length ? true : false);
  const currentReadingLoaded = $derived(realtimeStore?.currentReadingLoaded ?? true);
  // A failed glucose read leaves `entries` empty without saying the instance has no readings, so
  // the check stays in loading and the chart stays up instead of the first-reading empty state.
  const recentHistoryReady = $derived(
    currentReadingLoaded && !realtimeStore?.readFailed("glucose")
  );
  const hasDataNow = $derived(
    hasInitialGlucose || hasRecentHistory || (realtimeStore ? realtimeStore.currentBG > 0 : false)
  );

  const readsGlucose = $derived(satisfiesScope(data.effectivePermissions, "glucose.read"));

  const widgets = $derived(featureSettings?.widgets);
  const showsChart = $derived(
    isMainSectionEnabled(widgets, WidgetId.GlucoseChart) && !chartRefused(data.effectivePermissions)
  );

  // Get enabled top widgets from persisted appearance store
  const topWidgets = $derived(dashboardTopWidgets.current);
  // The Current glucose widget attaches this mark to its own tile while it carries the reading.
  const readingInWidget = $derived(showsCurrentGlucoseWidget(topWidgets));

  // The Nightscout theme lays the dashboard out as cgm-remote-monitor does: its own header,
  // no widget grid, and the header's Hours row sets the chart's window.
  const nightscoutLayout = $derived(colorTheme.current === "nightscout");

  const isMobile = new IsMobile();
  const print = new PrintMode();
  // Hydration has to draw what the server drew, which knows the window from this device's last visit.
  let hydrated = $state(false);
  onMount(() => {
    hydrated = true;
  });
  const wide = $derived(hydrated ? !isMobile.current : (data.wideWindow ?? false));
  // A viewer who may not read glucose finds none, which says nothing about the instance.
  const skipsFirstReadingCheck = $derived(hasDataNow || !readsGlucose);
  let chartConfirmed = $state(false);
  let chartHidden = $state(false);
  // A phone has the field at the top, with the menu button in it, in place of the header that other
  // pages have (+layout.svelte). Paper keeps the widget.
  const phone = $derived(!wide && !print.active && !nightscoutLayout);
  // In the last place Current glucose is next to the chart: it becomes a field, and a line leads
  // from it to the newest reading. Paper keeps the two apart.
  const joined = $derived(
    wide &&
      !print.active &&
      !nightscoutLayout &&
      showsChart &&
      (skipsFirstReadingCheck || chartConfirmed) &&
      endsWithCurrentGlucose(topWidgets)
  );
  const join = new ChartJoin();
  const continued = $derived(joined || (phone && showsChart));
  const widgetsBesideField = $derived(widgetsBesideCurrentGlucose(topWidgets));
  const pillsInChart = $derived(phone && showsChart && !chartHidden);

  // Get focusHours setting for chart default time range
  const focusHours = $derived(
    nightscoutLayout ? glucoseChartLookback.current : (featureSettings?.display?.focusHours ?? 12)
  );

  const showPredictions = $derived(showsPredictions(uiSettings));
  // Room under the last card for the floating Log event button, so it never covers content.
  const reserveFloatingAction = $derived(canLogEvents());
</script>

{#snippet notices()}
  <HistoryLimitNotice />
  <PrimaryCgmNotice />
{/snippet}

{#snippet menu()}
  <Sidebar.Trigger class="size-11 hover:bg-current/10 hover:text-current" />
{/snippet}

{#snippet pills()}
  <CurrentBGDisplay withoutReading />
{/snippet}

<!--
  Ungated: the grid's contents are a per-user preference (`dashboardTopWidgets`), and tenant settings
  carry no top-placement row to gate it with.
-->
{#snippet widgetGrid(widgets: WidgetId[])}
  <div
    {@attach coachmark({
      ...coachFor("quick-tour.widgets"),
    })}
  >
    <WidgetGrid {widgets} join={joined ? join : undefined} />
  </div>
{/snippet}

{#if data.PeoplePage}
  <data.PeoplePage />
{:else}
  <div
    class="@container p-3 @md:p-6 space-y-3 @md:space-y-6 {reserveFloatingAction
      ? 'max-md:pb-24'
      : ''}"
  >
    <h1 class="sr-only">Nocturne</h1>

    {#if !phone}
      {@render notices()}

      {#if nightscoutLayout}
        <div
          {@attach coachmark([coachFor("quick-tour.current-bg"), coachFor("share-tour.reading")])}
        >
          <CurrentBGDisplay layout="nightscout" />
        </div>
      {:else}
        <div
          {@attach 
            readingInWidget
              ? undefined
              : coachmark([coachFor("quick-tour.current-bg"), coachFor("share-tour.reading")])
          }
        >
          <CurrentBGDisplay />
        </div>
      {/if}

      <!-- Above the chart: setup counts as complete before all of it is done. -->
      <SetupStrip />
    {/if}

    <div
      class="flex {phone || joined
        ? 'flex-col gap-0'
        : 'flex-col-reverse gap-3 @md:flex-col @md:gap-6'}"
    >
      {#if phone}
        <DashboardGlucoseField {join} leading={menu} class="-mx-3 -mt-3 @md:-mx-6 @md:-mt-6" />
      {:else if !nightscoutLayout}
        {@render widgetGrid(topWidgets)}
      {/if}

      {#if showsChart}
        {#snippet glucoseChart(chartStays: boolean)}
          <div
            class="relative"
            {@attach 
              chartStays && readsGlucose
                ? coachmark([
                    coachFor("quick-tour.chart"),
                    coachFor("guest-tour.chart"),
                    coachFor("share-tour.chart"),
                  ])
                : undefined
            }
          >
            <GlucoseChartCard
              {showPredictions}
              initialPredictionsAvailable={data.initialPredictionsAvailable}
              defaultFocusHours={focusHours}
              {initialChartData}
              initialDataPending={chartPending}
              deferDrawing={data.canViewRealtimeData && !currentReadingLoaded}
              plotSnapshot={data.plotSnapshot}
              recordsPlotSize
              headerBelowPlot={continued}
              belowPlot={pillsInChart ? pills : undefined}
              currentReadings={continued ? join.times : undefined}
              onNewestReading={continued ? (position) => (join.reading = position) : undefined}
            />
            {#if continued}
              <ReadingLine {join} />
            {/if}
          </div>
        {/snippet}

        <FirstReadingChartArea
          chart={glucoseChart}
          bypass={skipsFirstReadingCheck}
          bind:chartConfirmed
          bind:chartHidden
          {recentHistoryReady}
          {hasRecentHistory}
        />
      {/if}
    </div>

    {#if phone}
      {#if !pillsInChart}
        {@render pills()}
      {/if}
      {@render notices()}
      <SetupStrip />
      {#if widgetsBesideField.length > 0}
        {@render widgetGrid(widgetsBesideField)}
      {/if}
    {/if}

    <!-- Below the reading and the chart, so it never competes with the current reading. -->
    <WrappedEntryCard />

    {#if isMainSectionEnabled(widgets, WidgetId.DailyStats)}
      <RecentEntriesCard />
    {/if}

    {#if isMainSectionEnabled(widgets, WidgetId.Treatments)}
      <RecentTreatmentsCard />
    {/if}

    <!-- On a phone the status line, and the Log event button in it, is hidden. -->
    <LogEventButton placement="floating" />
  </div>
{/if}
