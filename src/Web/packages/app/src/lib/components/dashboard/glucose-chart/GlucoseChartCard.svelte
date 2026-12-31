<script lang="ts">
  import type { Snippet } from "svelte";
  import { page } from "$app/state";
  import { lazyComponent } from "#lib/utils/lazy-component.svelte.js";
  import { findNearbyEntries, type EntryRef } from "./engine/nearby-entries";
  import { Card, CardContent, CardHeader, CardTitle } from "#lib/components/ui/card/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { IsMobile } from "#lib/hooks/is-mobile.svelte.js";
  import { getRealtimeStore } from "#lib/stores/realtime-store.svelte.js";
  import {
    predictionEnabled,
    predictionDisplayMode,
    glucoseChartLookback,
    glucoseUnits as glucoseUnitsPreference,
    glucoseRangePalette,
    chartLineColorMode,
    chartLineColor,
    chartPointColorMode,
    chartPointColor,
    chartShowPoints,
    chartAreaMode,
    chartAreaOpacity,
    colorTheme,
    type GlucoseUnits,
    type PredictionDisplayMode,
  } from "#lib/stores/appearance-store.svelte.js";
  import {
    GlucoseChartView,
    PredictionDisplayMode as ForecastMode,
    createLegendState,
    forecastFor,
    plotPadding,
    type MarkerClick,
  } from "@nocturne/charts";
  import PredictionSettings from "../PredictionSettings.svelte";
  import MiniOverviewChart from "../MiniOverviewChart.svelte";
  import ZoomIndicator from "./ZoomIndicator.svelte";
  import type { ChartRead } from "#lib/utils/chart-read.js";
  import type { ChartDataEngineOptions } from "./engine/chart-data-engine.svelte";
  import { createChartDataEngine } from "./engine/chart-data-engine.svelte";
  import { createPointInspection, syncInspectionDialogs } from "./engine/point-inspection.svelte";
  import {
    trackNewestReading,
    type NewestReadingPosition,
  } from "./engine/newest-reading-position.svelte";
  import { getPredictionStatus, type PredictionData } from "#lib/api/predictions.remote.js";
  import { held } from "#lib/api/held-query.svelte.js";
  import ForecastOffNote from "#lib/components/shared/ForecastOffNote.svelte";
  import { activeProfileManager } from "#lib/utils/profile-manager.svelte.js";
  import { PrintMode } from "#lib/components/charts/print/print-mode.svelte.js";
  import { chartTimeHref } from "./day-in-review";
  import { basalMayBeHidden, glucoseChartLabels } from "./chart-labels.svelte";
  import ChartEntryActions from "./ChartEntryActions.svelte";
  import { omittedTracks } from "./omitted-tracks";
  import ChartAccessNote from "./ChartAccessNote.svelte";
  import { canLogEvents, canWriteEntryKind } from "#lib/components/entries/can-log-events.js";
  import { afterNextPaint } from "#lib/utils/after-next-paint.js";
  import { chartFormat } from "#lib/utils/formatting.js";
  import { getRecordZone } from "#lib/hooks/record-zone.svelte.js";
  import { writePlotSize } from "./plot-size";

  interface Props {
    dateRange?: { from: Date | string; to: Date | string };
    initialChartData?: ChartRead | null;
    /** Whether `initialChartData` is still on its way behind the page. */
    initialDataPending?: boolean;
    /** Reads the chart's window, for a page that may hold its answer already. */
    readChartData?: ChartDataEngineOptions["readChartData"];
    externalPredictionData?: PredictionData | null;
    showPredictions?: boolean;
    /** Whether forecasts can be made, as the server found when it rendered the page. */
    initialPredictionsAvailable?: boolean | null;
    defaultFocusHours?: number;
    heightClass?: string;
    demoMode?: boolean;
    /**
     * While true the main plot is left undrawn in its reserved space, and it is drawn a frame after
     * this turns false. The dashboard holds it until the realtime store's current reading has
     * landed: the plot is the costliest thing on the page to draw, so drawn in the same task it
     * delays the current reading's paint behind it.
     */
    deferDrawing?: boolean;
    glucoseUnits?: GlucoseUnits;
    /**
     * The server's rendering of the plot (`#lib/server/plot-snapshot.js`), shown until the live
     * plot is drawn.
     */
    plotSnapshot?: string | null;
    /** Keep the plot's size where the server reads it, to render the next document's snapshot. */
    recordsPlotSize?: boolean;
    /** The legend's toggles, for a page whose charts share them; the chart's own when left out. */
    legend?: ReturnType<typeof createLegendState>;
    /** Heads the card in place of "Blood glucose". */
    title?: string;
    /**
     * Puts the title, the forecast controls and Reset zoom below the plot, leaves the overview
     * without a Reset zoom of its own, and leaves 36px free above the plot for what the page joins
     * to the chart, on which the card has no rounded corners. The Nightscout theme has no header to
     * move.
     */
    headerBelowPlot?: boolean;
    /** Directly below the plot, above the header that is there: see `headerBelowPlot`. */
    belowPlot?: Snippet;
    /** See {@link trackNewestReading}. */
    onNewestReading?: (position: NewestReadingPosition | null) => void;
    /** The times of the readings to report first, for {@link trackNewestReading}. */
    currentReadings?: readonly number[];
  }

  let {
    dateRange,
    initialChartData,
    initialDataPending = false,
    readChartData,
    externalPredictionData,
    showPredictions = true,
    initialPredictionsAvailable,
    defaultFocusHours,
    heightClass,
    demoMode,
    deferDrawing = false,
    glucoseUnits,
    plotSnapshot,
    recordsPlotSize = false,
    legend = createLegendState(),
    title,
    headerBelowPlot = false,
    belowPlot: ownBelowPlot,
    onNewestReading,
    currentReadings,
  }: Props = $props();

  const realtimeStore = getRealtimeStore();
  const zone = getRecordZone();

  // svelte-ignore state_referenced_locally
  let plotDrawn = $state(!deferDrawing);
  // True until the first live plot is complete, and never again: a plot mounted later, as after
  // printing, must not have the page load's picture over it.
  // svelte-ignore state_referenced_locally
  let awaitingFirstPlot = $state(!plotDrawn);
  $effect(() => {
    if (deferDrawing || plotDrawn) return;
    // Whatever ended the deferral paints before the plot is drawn.
    return afterNextPaint(() => (plotDrawn = true));
  });
  const displayDemoMode = $derived(demoMode ?? realtimeStore.demoMode);

  let plotWidth = $state(0);
  let plotHeight = $state(0);

  // Narrower than 672px (@2xl), the card drops its chrome (container queries, so the chart is
  // never remounted) and the axis gutters narrow, so the chart can use the full width. Until
  // the card is measured, the viewport stands in for its width.
  let cardWidth = $state(0);
  const isMobile = new IsMobile();
  const compact = $derived(cardWidth > 0 ? cardWidth < 672 : isMobile.current);
  const print = new PrintMode();

  // The Nightscout theme draws cgm-remote-monitor's focus and context charts: no card chrome,
  // no legend, ticks inside the right edge. Paper keeps the default chart.
  const nightscout = $derived(colorTheme.current === "nightscout" && !print.active);
  const headerBelow = $derived(headerBelowPlot && !nightscout);
  /** Below this the focus chart has no room for its treatment bubbles. */
  const NIGHTSCOUT_MIN_HEIGHT = 360;

  // index.js: the charts fill the window below the header, 70% focus and 30% context (chart.js).
  let nightscoutFrame = $state<HTMLDivElement>();
  let nightscoutHeight = $state(0);
  $effect(() => {
    const frame = nightscoutFrame;
    if (!frame) return;
    const measure = () => {
      const top = frame.getBoundingClientRect().top + window.scrollY;
      nightscoutHeight = Math.max(NIGHTSCOUT_MIN_HEIGHT, window.innerHeight - top - 10);
    };
    measure();
    const observer = new ResizeObserver(measure);
    observer.observe(document.body);
    window.addEventListener("resize", measure);
    return () => {
      observer.disconnect();
      window.removeEventListener("resize", measure);
    };
  });

  const chartPadding = $derived(
    nightscout ? { left: 0, right: 0, top: 0, bottom: 30 } : plotPadding(compact, print.active)
  );

  $effect(() => {
    if (!recordsPlotSize || print.active || plotWidth === 0 || plotHeight === 0 || cardWidth === 0)
      return;
    writePlotSize({ width: plotWidth, height: plotHeight, compact, wide: !isMobile.current });
  });

  // ===== ENGINE =====
  const engine = createChartDataEngine({
    get dateRange() {
      return dateRange;
    },
    get focusHours() {
      return defaultFocusHours;
    },
    get initialChartData() {
      return initialChartData;
    },
    get initialDataPending() {
      return initialDataPending;
    },
    get readChartData() {
      return readChartData;
    },
    get externalPredictionData() {
      return externalPredictionData;
    },
    get enablePredictions() {
      return showPredictions;
    },
    get initialPredictionsAvailable() {
      return initialPredictionsAvailable;
    },
  });

  // ===== POINT INSPECTION =====
  const inspection = createPointInspection(
    engine.finders,
    {
      iobData: () => engine.iobData,
      iobMissingSettings: () => engine.iobMissingSettings,
      cobMissingSettings: () => engine.cobMissingSettings,
      cobData: () => engine.cobData,
      basalData: () => engine.basalData,
      bolusMarkers: () => engine.bolusMarkers,
      carbMarkers: () => engine.carbMarkers,
    },
    () => glucoseUnits,
    (time) => canLogEvents() || findAllNearbyEntries(time).length > 0,
    () => basalMayBeHidden(page.data)
  );

  // ===== BRUSH / ZOOM =====
  let brushDomain = $state<[Date, Date] | null>(null);
  const isZoomed = $derived(brushDomain !== null);

  let cardElement = $state<HTMLElement>();
  let plotElement = $state<HTMLElement>();
  let headerElement = $state<HTMLElement | null>(null);
  const newestReading = trackNewestReading({
    view: engine,
    ready: () => !awaitingFirstPlot,
    axis: () => (print.active ? engine.displayDateRange : engine.displayDateRangeWithPredictions),
    zoom: () => brushDomain,
    card: () => cardElement,
    plot: () => plotElement,
    above: () => headerElement,
    report: () => onNewestReading,
    current: () => currentReadings,
  });

  let titleElement = $state<HTMLElement | null>(null);
  let resetButton = $state<HTMLElement | null>(null);

  function resetZoom() {
    brushDomain = null;
    // The button goes with the zoom, and it is the only one while the header is below the plot.
    if (headerBelow) titleElement?.focus({ preventScroll: true });
  }

  /** The Reset zoom that has the keyboard focus, also once it is gone with the focus. */
  let focusedReset: HTMLElement | null = null;

  function handleFocusIn({ target }: FocusEvent) {
    const button = target instanceof HTMLElement ? target : null;
    const resets = button === resetButton || button?.closest(".mini-overview-chart");
    focusedReset = resets ? button : null;
  }

  function handleFocusOut({ target }: FocusEvent) {
    // A button that is taken out of the page is only gone after this event. One in a window that
    // is left keeps the focus, and paper hides it for a moment.
    queueMicrotask(() => {
      if (focusedReset !== target || !focusedReset?.isConnected) return;
      if (document.activeElement !== target && !print.active) focusedReset = null;
    });
  }

  // The header and its Reset zoom are drawn anew on the other side of the plot, and the overview's
  // goes, so the one that is left takes the focus from either. An $effect.pre runs after they went.
  $effect(() => {
    void headerBelow;
    if (!isZoomed) focusedReset = null;
    if (!resetButton || !focusedReset || focusedReset.isConnected) return;
    focusedReset = null;
    if (document.activeElement === document.body) resetButton.focus({ preventScroll: true });
  });

  function handleMiniChartBrush(domain: [Date, Date] | null) {
    if (domain) {
      const now = Date.now();
      const selectionEnd = Math.min(domain[1].getTime(), now);
      const spanMs = selectionEnd - domain[0].getTime();
      const spanHours = spanMs / (60 * 60 * 1000);
      const roundedSpan = Math.round(spanHours * 2) / 2;
      const clampedSpan = Math.max(1, Math.min(48, roundedSpan));
      glucoseChartLookback.current = clampedSpan;
      brushDomain = domain;
    } else {
      brushDomain = null;
    }
  }

  // ===== PREDICTIONS =====
  // A printed report is a record of what happened; a forecast made at print
  // time is not part of it.
  const effectiveShowPredictions = $derived(
    showPredictions && engine.effectiveShowPredictions && !print.active
  );
  const predictionOptions = $derived({
    show: effectiveShowPredictions,
    displayMode: predictionDisplayMode.current,
    enabled: predictionEnabled.current,
  });

  // The controls' line is held until the prediction status says nothing will fill it.
  const reservePredictionControls = $derived(
    showPredictions && engine.predictionAvailability !== "unavailable"
  );

  // The engine reads the same status on mount, so this shares its request. A forecast the caller
  // draws (the APS one) is not the server forecast the status speaks for.
  const forecastOff = $derived(
    effectiveShowPredictions &&
      externalPredictionData === undefined &&
      engine.predictionAvailability === "available"
      ? (held(getPredictionStatus({})).current?.missingSetting ?? null)
      : null
  );

  let predictionModeValue = $state(predictionDisplayMode.current);

  function handlePredictionModeChange(value: PredictionDisplayMode) {
    if (value && value !== predictionModeValue) {
      predictionModeValue = value;
      predictionDisplayMode.current = value;
    }
  }

  // ===== ENTRY EDIT / MARKER CLICK =====
  let entryActions = $state<ReturnType<typeof ChartEntryActions>>();

  function findAllNearbyEntries(time: Date): EntryRef[] {
    return findNearbyEntries(
      [
        ["bolus", engine.bolusMarkers],
        ["carbs", engine.carbMarkers],
        ["bgCheck", engine.bgCheckMarkers],
        ["deviceEvent", engine.deviceEventMarkers],
        [
          "basalInjection",
          engine.basalInjectionMarkers.map(({ id, time: at }) => ({ recordId: id, time: at })),
        ],
        [
          "note",
          engine.notes
            .filter((note) => note.standsAlone)
            .map(({ id, time: at }) => ({ recordId: id, time: at })),
        ],
      ],
      time
    );
  }

  const handleMarkerClick: MarkerClick = (recordId, time) => {
    void entryActions?.openRecord(recordId, time);
  };

  const hasTreatmentContext = $derived(
    inspection.entry != null ||
      inspection.context?.nearbyBolus != null ||
      inspection.context?.nearbyCarbs != null
  );

  /** The marker whose record Edit in the treatment details opens, when the person may change it. */
  const editableMarker = $derived.by(() => {
    const { nearbyBolus, nearbyCarbs } = inspection.context ?? {};
    const [kind, marker] = nearbyBolus?.recordId
      ? (["bolus", nearbyBolus] as const)
      : (["carbs", nearbyCarbs] as const);
    return marker?.recordId && canWriteEntryKind(kind)
      ? { recordId: marker.recordId, time: marker.time }
      : undefined;
  });

  function closeAllInspections() {
    inspection.close();
  }

  // ===== MINI OVERVIEW DATA =====
  const miniForecast = $derived(
    forecastFor(predictionOptions, engine.predictionData, ForecastMode.Main) ?? []
  );
  const miniAxisMax = $derived(engine.glucoseAxisMaxOver(engine.fullXDomain, miniForecast));
  const miniSelectedDomain = $derived<[Date, Date]>(
    brushDomain ?? [
      engine.displayDateRangeWithPredictions.from,
      engine.displayDateRangeWithPredictions.to,
    ]
  );

  const glucoseInspectionDialog = lazyComponent(
    () => import("./dialogs/GlucoseInspectionDialog.svelte")
  );
  const deliveryInspectionDialog = lazyComponent(
    () => import("./dialogs/DeliveryInspectionDialog.svelte")
  );
  const treatmentInspectionDialog = lazyComponent(
    () => import("./dialogs/TreatmentInspectionDialog.svelte")
  );
  syncInspectionDialogs(() => inspection, {
    glucose: glucoseInspectionDialog,
    delivery: deliveryInspectionDialog,
    treatment: treatmentInspectionDialog,
  });
</script>

{#snippet snapshot()}
  <div
    class="first-reading h-full w-full overflow-hidden"
    data-testid="plot-snapshot"
    aria-hidden="true"
  >
    <!-- eslint-disable-next-line svelte/no-at-html-tags -- the server's own render of this chart's components, no user input -->
    {@html plotSnapshot}
  </div>
{/snippet}

{#snippet header()}
  {#if !nightscout}
    <CardHeader
      bind:ref={headerElement}
      class={
        headerBelow
          ? "pt-4 pb-2 px-1 @max-md/main:px-3 @2xl/chart-card:px-4"
          : "pb-2 px-1 @2xl/chart-card:px-6"
      }
    >
      <div class="flex items-center justify-between flex-wrap gap-2">
        <CardTitle
          bind:ref={titleElement}
          tabindex={headerBelow ? -1 : undefined}
          class="flex items-center gap-2"
        >
          {#if title}{title}{:else}Blood glucose{/if}
          {#if displayDemoMode}
            <Badge variant="demo">Demo</Badge>
          {/if}
        </CardTitle>

        <!-- Until the prediction status says there is nothing to show, this slot holds the
           controls' space whether or not they render, so the plot does not move when the status
           arrives: min-h-8 is the segmented xs toggle's height (h-7 items in a p-0.5 track), and
           below @lg the controls do not fit beside the title, so the slot takes its own line. -->
        <div
          data-testid="prediction-controls"
          class="flex items-center gap-2 print:hidden {reservePredictionControls
            ? 'min-h-8 basis-full @lg:basis-auto'
            : ''}"
        >
          {#if forecastOff}
            <ForecastOffNote
              setting={forecastOff}
              profileManager={activeProfileManager}
              class="text-xs text-muted-foreground"
            />
          {:else}
            <PredictionSettings
              showPredictions={effectiveShowPredictions}
              predictionMode={predictionModeValue}
              onPredictionModeChange={handlePredictionModeChange}
            />
          {/if}
        </div>
      </div>
    </CardHeader>
  {/if}
{/snippet}

{#snippet zoomIndicator()}
  <ZoomIndicator {isZoomed} brushXDomain={brushDomain} onResetZoom={resetZoom} bind:resetButton />
{/snippet}

{#snippet chartBody()}
  {#if !headerBelow}
    {@render header()}
  {/if}

  <!-- The bare plot reaches into the page's gutter only while <main> is phone-width, where
       pages pad p-3: a narrow chart on a wide page, e.g. a clock builder preview, stays in
       its box. -->
  <CardContent
    class={[
      nightscout ? "p-0" : "p-0 @max-md/main:-mx-2 @2xl/chart-card:p-2",
      headerBelow && "pt-9 @2xl/chart-card:pt-3",
    ]}
  >
    {#if !headerBelow}
      {@render zoomIndicator()}
    {/if}

    <GlucoseChartView
      view={engine}
      {inspection}
      {legend}
      glucoseUnits={glucoseUnits ?? glucoseUnitsPreference.current}
      rangePalette={glucoseRangePalette.current}
      labels={glucoseChartLabels(basalMayBeHidden(page.data))}
      format={{ ...chartFormat(), timeZone: zone.current }}
      printing={print.active}
      padding={chartPadding}
      {brushDomain}
      heightClass={heightClass ?? (nightscout ? "h-(--ns-focus-height)" : undefined)}
      variant={nightscout ? "nightscout" : "default"}
      draw={plotDrawn}
      scheduleStep={awaitingFirstPlot ? afterNextPaint : undefined}
      onDrawn={() => (awaitingFirstPlot = false)}
      placeholder={awaitingFirstPlot && plotSnapshot ? snapshot : undefined}
      bind:plotWidth
      bind:plotHeight
      bind:plotElement
      onGlucosePlot={onNewestReading ? newestReading.onGlucosePlot : undefined}
      appearance={{
        lineColorMode: chartLineColorMode.current,
        lineColor: chartLineColor.current,
        pointColorMode: chartPointColorMode.current,
        pointColor: chartPointColor.current,
        showPoints: chartShowPoints.current,
        areaMode: chartAreaMode.current,
        areaOpacity: chartAreaOpacity.current,
      }}
      predictions={predictionOptions}
      onMarkerClick={handleMarkerClick}
      timeHref={chartTimeHref()}
      omittedTracks={omittedTracks(engine.withheldCategories, !!page.data.isShareHost)}
    >
      {#snippet belowPlot()}
        {#if headerBelow}
          {@render ownBelowPlot?.()}
          {@render header()}
          {@render zoomIndicator()}
        {/if}
        {#if engine.glucoseData.length > 0}
          <MiniOverviewChart
            variant={nightscout ? "nightscout" : "default"}
            data={engine.glucoseData}
            fullXDomain={[engine.fullXDomain.from, engine.fullXDomain.to]}
            selectedXDomain={miniSelectedDomain}
            yDomain={[0, miniAxisMax]}
            expanded={true}
            onSelectionChange={(domain) => handleMiniChartBrush(domain)}
            forecast={miniForecast}
            {isZoomed}
            withoutReset={headerBelow}
            thresholds={engine.thresholds}
            lineColorMode={chartLineColorMode.current}
            lineColor={chartLineColor.current}
            areaMode={chartAreaMode.current}
            areaOpacity={chartAreaOpacity.current}
            padding={{
              left: chartPadding.left,
              right: chartPadding.right,
              top: nightscout ? 4 : 20,
              bottom: nightscout ? 30 : 20,
            }}
          />
        {/if}
      {/snippet}
    </GlucoseChartView>
    <ChartAccessNote view={engine} />
  </CardContent>
{/snippet}

<div
  class="@container/chart-card"
  bind:this={cardElement}
  bind:clientWidth={cardWidth}
  onfocusin={handleFocusIn}
  onfocusout={handleFocusOut}
>
  {#if nightscout}
    <div
      bind:this={nightscoutFrame}
      class="@container bg-(--ns-chart-bg)"
      style:--ns-focus-height="{Math.round((nightscoutHeight || 600) * 0.7)}px"
      style:--ns-context-height="{Math.round((nightscoutHeight || 600) * 0.3)}px"
      data-testid="nightscout-chart"
    >
      {@render chartBody()}
    </div>
  {:else}
    <Card
      bareWhenNarrow
      size="compactPrint"
      joins={headerBelow ? "previous" : undefined}
      class={[
        "@container",
        // Under the field of a phone, which goes from edge to edge.
        headerBelow &&
          "max-md:rounded-none max-md:border-0 max-md:bg-transparent max-md:shadow-none",
      ]}
    >
      {@render chartBody()}
    </Card>
  {/if}
</div>

<!-- The picker step of point inspection, marker disambiguation, and the entry editor. -->
<ChartEntryActions bind:this={entryActions} {inspection} findNearby={findAllNearbyEntries} />

{#if inspection.timestamp && inspection.context}
  {#if glucoseInspectionDialog.component}
    <glucoseInspectionDialog.component
      {glucoseUnits}
      bind:open={glucoseInspectionDialog.open}
      timestamp={inspection.timestamp}
      glucoseValue={inspection.glucosePoint?.sgv}
      outsideSensorRange={inspection.glucosePoint?.outsideSensorRange}
      glucoseColor={inspection.glucosePoint?.color}
      invalid={inspection.glucosePoint?.invalid}
      direction={inspection.glucosePoint?.direction}
      previousGlucoseValue={inspection.context.previousGlucoseValue}
      minutesSincePrevious={inspection.context.minutesSincePrevious}
      dataSource={inspection.context.dataSource}
      glucoseData={engine.glucoseData}
      thresholds={engine.thresholds}
      iob={inspection.context.iob}
      iobMissingSettings={inspection.context.iobMissingSettings}
      cobMissingSettings={inspection.context.cobMissingSettings}
      cob={inspection.context.cob}
      basalRate={inspection.context.basalRate}
      scheduledBasalRate={inspection.context.scheduledBasalRate}
      basalOrigin={inspection.context.basalOrigin}
      basalCountedByBolus={inspection.context.basalCountedByBolus}
      pumpMode={inspection.context.pumpMode}
      overrideState={inspection.context.overrideState}
      profileName={inspection.context.profileName}
      activityStates={inspection.context.activityStates}
      hasDeliveryContext={inspection.context.basalOrigin != null}
      {hasTreatmentContext}
      onClose={closeAllInspections}
      onNavigateDelivery={() => inspection.navigateTo("delivery")}
      onNavigateTreatment={() => inspection.navigateTo("treatment")}
    />
  {/if}

  {#if deliveryInspectionDialog.component}
    <deliveryInspectionDialog.component
      {glucoseUnits}
      bind:open={deliveryInspectionDialog.open}
      timestamp={inspection.timestamp}
      basalRate={inspection.context.basalRate}
      scheduledBasalRate={inspection.context.scheduledBasalRate}
      basalOrigin={inspection.context.basalOrigin}
      basalCountedByBolus={inspection.context.basalCountedByBolus}
      pumpMode={inspection.context.pumpMode}
      overrideState={inspection.context.overrideState}
      profileName={inspection.context.profileName}
      activityStates={inspection.context.activityStates}
      iob={inspection.context.iob}
      iobMissingSettings={inspection.context.iobMissingSettings}
      cobMissingSettings={inspection.context.cobMissingSettings}
      isStaleBasal={inspection.context.isStaleBasal}
      dataSource={inspection.context.dataSource}
      glucoseData={engine.glucoseData}
      thresholds={engine.thresholds}
      hasGlucoseContext={true}
      {hasTreatmentContext}
      onClose={closeAllInspections}
      onNavigateGlucose={() => inspection.navigateTo("glucose")}
      onNavigateTreatment={() => inspection.navigateTo("treatment")}
    />
  {/if}

  {#if treatmentInspectionDialog.component}
    <treatmentInspectionDialog.component
      {glucoseUnits}
      bind:open={treatmentInspectionDialog.open}
      timestamp={inspection.timestamp}
      entry={inspection.entry?.entry}
      correlatedRecords={inspection.entry?.correlated}
      bolusInsulin={inspection.context.nearbyBolus?.insulin}
      bolusType={inspection.context.nearbyBolus?.bolusType}
      bolusDataSource={inspection.context.nearbyBolus?.dataSource}
      extendedPartInBasal={legend.basal && inspection.context.nearbyBolus?.extendedPartInBasal}
      carbGrams={inspection.context.nearbyCarbs?.carbs}
      carbLabel={inspection.context.nearbyCarbs?.label}
      carbMealPeriod={inspection.context.nearbyCarbs?.mealPeriod}
      carbDataSource={inspection.context.nearbyCarbs?.dataSource}
      iob={inspection.context.iob}
      iobMissingSettings={inspection.context.iobMissingSettings}
      cobMissingSettings={inspection.context.cobMissingSettings}
      cob={inspection.context.cob}
      glucoseValue={inspection.glucosePoint?.invalid ? undefined : inspection.glucosePoint?.sgv}
      outsideSensorRange={inspection.glucosePoint?.outsideSensorRange}
      glucoseData={engine.glucoseData}
      thresholds={engine.thresholds}
      hasGlucoseContext={true}
      hasDeliveryContext={inspection.context.basalOrigin != null}
      onClose={closeAllInspections}
      onNavigateGlucose={() => inspection.navigateTo("glucose")}
      onNavigateDelivery={() => inspection.navigateTo("delivery")}
      onEditEntry={
        editableMarker
          ? () => {
              const { recordId, time } = editableMarker;
              closeAllInspections();
              handleMarkerClick(recordId, time);
            }
          : undefined
      }
    />
  {/if}
{/if}
