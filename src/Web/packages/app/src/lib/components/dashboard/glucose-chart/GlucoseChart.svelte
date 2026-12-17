<script lang="ts">
  import { lazyComponent } from "#lib/utils/lazy-component.svelte.js";
  import { findNearbyEntries } from "./engine/nearby-entries";
  import type { Snippet } from "svelte";
  import type { TransformedChartData } from "@nocturne/charts/core";
  import type { PredictionData } from "#lib/api/predictions.remote.js";
  import type { GlucoseChartContext, LegendState } from "@nocturne/charts";
  import type { EntryRecord } from "#lib/constants/entry-categories.js";
  import { createChartDataEngine } from "./engine/chart-data-engine.svelte";
  import { createPointInspection, syncInspectionDialogs } from "./engine/point-inspection.svelte";
  import { getRealtimeStore } from "#lib/stores/realtime-store.svelte.js";
  import {
    chartLineColorMode,
    chartLineColor,
    chartPointColorMode,
    chartPointColor,
    chartShowPoints,
    chartAreaMode,
    chartAreaOpacity,
    predictionDisplayMode,
    predictionEnabled,
  } from "#lib/stores/appearance-store.svelte.js";

  // Shell & tracks
  import GlucoseChartShell from "./GlucoseChartShell.svelte";
  import {
    BasalTrack,
    SwimLaneTrack,
    ThresholdRules,
    TemporaryTargetTrack,
    DataExclusionTrack,
    GlucoseTrack,
    PredictionTrack,
    IobCobTrack,
    DeviceEventMarkers,
    SystemEventMarkers,
    TrackerMarkers,
    BgCheckMarkers,
    ChartHighlight,
    ChartTooltip,
  } from "@nocturne/charts";
  import { openDayInReview } from "./day-in-review";

  import ChartEntryActions from "./ChartEntryActions.svelte";
  import { canLogEvents } from "#lib/components/entries/can-log-events.js";

  interface Props {
    dateRange?: { from: Date | string; to: Date | string };
    focusHours?: number;
    initialChartData?: TransformedChartData | null;
    initialWindowStart?: number;
    streamedHistoricalData?: Promise<TransformedChartData | null>;
    externalPredictionData?: PredictionData | null;
    enablePredictions?: boolean;
    demoMode?: boolean;
    heightClass?: string;
    enableInspection?: boolean;
    legend?: LegendState;
    brushDomain?: [Date, Date] | null;
    selectionDomain?: [Date, Date] | null;
    onSelectionChange?: (domain: [Date, Date] | null) => void;
    annotations?: Snippet<[GlucoseChartContext]>;
    tooltipExtras?: Snippet<[{ time: Date }]>;
  }

  let {
    dateRange,
    focusHours,
    initialChartData,
    initialWindowStart,
    streamedHistoricalData,
    externalPredictionData,
    enablePredictions,
    demoMode,
    heightClass = "h-full",
    enableInspection = true,
    legend,
    brushDomain,
    selectionDomain,
    onSelectionChange,
    annotations,
    tooltipExtras,
  }: Props = $props();

  // ---- Engine ----
  const engine = createChartDataEngine({
    get dateRange() {
      return dateRange;
    },
    get focusHours() {
      return focusHours;
    },
    get initialChartData() {
      return initialChartData;
    },
    get initialWindowStart() {
      return initialWindowStart;
    },
    get streamedHistoricalData() {
      return streamedHistoricalData;
    },
    get externalPredictionData() {
      return externalPredictionData;
    },
    get enablePredictions() {
      return enablePredictions;
    },
    get demoMode() {
      return demoMode;
    },
  });

  const predictions = $derived({
    show: enablePredictions !== false,
    displayMode: predictionDisplayMode.current,
    enabled: predictionEnabled.current,
  });

  // ---- Point inspection ----
  // svelte-ignore state_referenced_locally
  const inspection = enableInspection
    ? createPointInspection(
        engine.finders,
        () => engine.glucoseData,
        {
          iobData: () => engine.iobData,
          noInsulinActionTime: () => engine.noInsulinActionTime,
          cobMissingSettings: () => engine.cobMissingSettings,
          cobData: () => engine.cobData,
          basalData: () => engine.basalData,
        },
        undefined,
        canLogEvents
      )
    : undefined;

  // ---- Realtime store (for entry lookups) ----
  const realtimeStore = getRealtimeStore();

  // ---- Entry edit ----
  let entryActions = $state<ReturnType<typeof ChartEntryActions>>();

  function findAllNearbyEntries(time: Date): EntryRecord[] {
    return findNearbyEntries(
      [...engine.bolusMarkers, ...engine.carbMarkers, ...engine.deviceEventMarkers],
      time,
      (id) => realtimeStore.findEntryByTreatmentId(id)
    );
  }

  function handleMarkerClick(treatmentId: string) {
    void entryActions?.editTreatment(treatmentId);
  }

  function closeAllInspections() {
    inspection?.close();
  }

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

<GlucoseChartShell
  {engine}
  {predictions}
  {inspection}
  {legend}
  {brushDomain}
  {heightClass}
  {selectionDomain}
  {onSelectionChange}
>
  {#snippet tracks(ctx)}
    <BasalTrack />
    <SwimLaneTrack />
    <DataExclusionTrack />
    <ThresholdRules />
    <TemporaryTargetTrack />
    <GlucoseTrack
      lineColorMode={chartLineColorMode.current}
      lineColor={chartLineColor.current}
      pointColorMode={chartPointColorMode.current}
      pointColor={chartPointColor.current}
      showPoints={chartShowPoints.current}
      areaMode={chartAreaMode.current}
      areaOpacity={chartAreaOpacity.current}
    />
    <BgCheckMarkers />
    {#if predictions.show}
      <PredictionTrack displayMode={predictions.displayMode} enabled={predictions.enabled} />
    {/if}
    <IobCobTrack onMarkerClick={enableInspection ? handleMarkerClick : undefined} />
    <DeviceEventMarkers onMarkerClick={enableInspection ? handleMarkerClick : undefined} />
    <SystemEventMarkers />
    <TrackerMarkers />
    {@render annotations?.(ctx)}
    <ChartHighlight />
  {/snippet}
  {#snippet overlays()}
    <ChartTooltip {tooltipExtras} onTimeClick={openDayInReview} />
  {/snippet}
</GlucoseChartShell>

<!-- The picker step of point inspection, marker disambiguation, and the entry editor. -->
{#if enableInspection}
  <ChartEntryActions bind:this={entryActions} {inspection} findNearby={findAllNearbyEntries} />
{/if}

{#if inspection}
  {#if inspection.timestamp && inspection.glucosePoint && inspection.context}
    {#if glucoseInspectionDialog.component}
      <glucoseInspectionDialog.component
        bind:open={glucoseInspectionDialog.open}
        timestamp={inspection.timestamp}
        glucoseValue={inspection.glucosePoint.sgv}
        glucoseColor={inspection.glucosePoint.color}
        invalid={inspection.glucosePoint.invalid}
        previousGlucoseValue={inspection.context.previousGlucoseValue}
        dataSource={inspection.context.dataSource}
        glucoseData={engine.glucoseData}
        highThreshold={engine.thresholds.high}
        lowThreshold={engine.thresholds.low}
        iob={inspection.context.iob}
        noInsulinActionTime={inspection.context.noInsulinActionTime}
        cobMissingSettings={inspection.context.cobMissingSettings}
        cob={inspection.context.cob}
        basalRate={inspection.context.basalRate}
        scheduledBasalRate={inspection.context.scheduledBasalRate}
        basalOrigin={inspection.context.basalOrigin}
        pumpMode={inspection.context.pumpMode}
        overrideState={inspection.context.overrideState}
        profileName={inspection.context.profileName}
        activityStates={inspection.context.activityStates}
        hasDeliveryContext={inspection.context.basalRate != null}
        hasTreatmentContext={inspection.context.nearbyBolus != null ||
          inspection.context.nearbyCarbs != null}
        onClose={closeAllInspections}
        onNavigateDelivery={() => inspection.navigateTo("delivery")}
        onNavigateTreatment={() => inspection.navigateTo("treatment")}
      />
    {/if}

    {#if deliveryInspectionDialog.component}
      <deliveryInspectionDialog.component
        bind:open={deliveryInspectionDialog.open}
        timestamp={inspection.timestamp}
        basalRate={inspection.context.basalRate}
        scheduledBasalRate={inspection.context.scheduledBasalRate}
        basalOrigin={inspection.context.basalOrigin}
        pumpMode={inspection.context.pumpMode}
        overrideState={inspection.context.overrideState}
        profileName={inspection.context.profileName}
        activityStates={inspection.context.activityStates}
        iob={inspection.context.iob}
        noInsulinActionTime={inspection.context.noInsulinActionTime}
        cobMissingSettings={inspection.context.cobMissingSettings}
        isStaleBasal={inspection.context.isStaleBasal}
        dataSource={inspection.context.dataSource}
        glucoseData={engine.glucoseData}
        highThreshold={engine.thresholds.high}
        lowThreshold={engine.thresholds.low}
        hasGlucoseContext={true}
        hasTreatmentContext={inspection.context.nearbyBolus != null ||
          inspection.context.nearbyCarbs != null}
        onClose={closeAllInspections}
        onNavigateGlucose={() => inspection.navigateTo("glucose")}
        onNavigateTreatment={() => inspection.navigateTo("treatment")}
      />
    {/if}

    {#if treatmentInspectionDialog.component}
      <treatmentInspectionDialog.component
        bind:open={treatmentInspectionDialog.open}
        timestamp={inspection.timestamp}
        bolusInsulin={inspection.context.nearbyBolus?.insulin}
        bolusType={inspection.context.nearbyBolus?.bolusType}
        bolusDataSource={inspection.context.nearbyBolus?.dataSource}
        carbGrams={inspection.context.nearbyCarbs?.carbs}
        carbLabel={inspection.context.nearbyCarbs?.label}
        carbMealPeriod={inspection.context.nearbyCarbs?.mealPeriod}
        carbDataSource={inspection.context.nearbyCarbs?.dataSource}
        iob={inspection.context.iob}
        noInsulinActionTime={inspection.context.noInsulinActionTime}
        cobMissingSettings={inspection.context.cobMissingSettings}
        cob={inspection.context.cob}
        glucoseValue={inspection.glucosePoint.invalid ? undefined : inspection.glucosePoint.sgv}
        glucoseData={engine.glucoseData}
        highThreshold={engine.thresholds.high}
        lowThreshold={engine.thresholds.low}
        hasGlucoseContext={true}
        hasDeliveryContext={inspection.context.basalRate != null}
        onClose={closeAllInspections}
        onNavigateGlucose={() => inspection.navigateTo("glucose")}
        onNavigateDelivery={() => inspection.navigateTo("delivery")}
        onEditEntry={() => {
          const treatmentId =
            inspection.context?.nearbyBolus?.treatmentId ??
            inspection.context?.nearbyCarbs?.treatmentId;
          closeAllInspections();
          if (treatmentId) handleMarkerClick(treatmentId);
        }}
      />
    {/if}
  {/if}
{/if}
