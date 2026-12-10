<!--
  A clock face's chart element, drawn from the chart window the face's data source holds rather than
  from the realtime store, so it draws the same on a public clock link as in the editor.
-->
<script lang="ts">
  import { Now } from "#lib/hooks/now.svelte.js";
  import type { GlucoseUnits } from "#lib/stores/appearance-store.svelte.js";
  import GlucoseChartShell from "#lib/components/dashboard/glucose-chart/GlucoseChartShell.svelte";
  import { mergeRealtimeGlucose } from "#lib/components/dashboard/glucose-chart/engine/merge-glucose.js";
  import {
    BasalTrack,
    createChartDataView,
    DeviceEventMarkers,
    GlucoseTrack,
    IobCobTrack,
    PredictionTrack,
    ThresholdRules,
    TrackerMarkers,
    type LegendState,
    type PredictionDisplayMode,
  } from "@nocturne/charts";
  import type { LineColorMode } from "@nocturne/charts/core";
  import type { ClockChartConfig } from "#lib/api/index.js";
  import {
    DEFAULT_CHART_SETTINGS,
    DEFAULT_ELEMENT_HOURS,
    getClockFaceDataSource,
  } from "./clock-face-data.svelte";

  interface Props {
    chartConfig: ClockChartConfig | undefined;
    hours: number | undefined;
    glucoseUnits: GlucoseUnits;
  }

  let { chartConfig, hours, glucoseUnits }: Props = $props();

  const source = getClockFaceDataSource();
  const HOUR_MS = 60 * 60 * 1000;

  const now = new Now(30_000);

  const nowMinute = $derived(Math.floor(now.current / 60000) * 60000);
  const predictionMinutes = $derived(
    chartConfig?.predictionMinutes ?? DEFAULT_CHART_SETTINGS.predictionMinutes
  );
  // The API refuses a value outside its allowed lists, so a face's strings are members of these unions.
  /* eslint-disable @typescript-eslint/consistent-type-assertions */
  const predictionDisplayMode = $derived(
    (chartConfig?.predictionDisplayMode ??
      DEFAULT_CHART_SETTINGS.predictionDisplayMode) as PredictionDisplayMode
  );
  const lineColorMode = $derived(
    (chartConfig?.lineColorMode ??
      DEFAULT_CHART_SETTINGS.lineColorMode) as LineColorMode
  );
  /* eslint-enable @typescript-eslint/consistent-type-assertions */
  const lineColor = $derived(
    chartConfig?.lineColor ?? DEFAULT_CHART_SETTINGS.lineColor
  );
  const lookbackHours = $derived(hours || DEFAULT_ELEMENT_HOURS);
  const showPredictions = $derived(
    (chartConfig?.showPredictions ?? false) && source.predictions !== null
  );
  const displayDateRange = $derived({
    from: new Date(nowMinute - lookbackHours * HOUR_MS),
    to: new Date(nowMinute),
  });
  const withPredictions = $derived({
    from: displayDateRange.from,
    to: showPredictions
      ? new Date(nowMinute + predictionMinutes * 60 * 1000)
      : displayDateRange.to,
  });

  const view = createChartDataView({
    get serverChartData() {
      return source.chart;
    },
    get glucoseData() {
      return mergeRealtimeGlucose(
        source.chart,
        [],
        displayDateRange.from.getTime(),
        displayDateRange.to.getTime()
      );
    },
    get predictionData() {
      return source.predictions;
    },
    predictionError: null,
    chartDataError: null,
    get predictionServiceAvailable() {
      return source.predictions !== null;
    },
    get predictionAvailability() {
      return source.predictions !== null ? "available" : "unavailable";
    },
    get effectiveShowPredictions() {
      return showPredictions;
    },
    get nowMinute() {
      return nowMinute;
    },
    get lookbackHours() {
      return lookbackHours;
    },
    get fullDataRange() {
      return displayDateRange;
    },
    get displayDateRange() {
      return displayDateRange;
    },
    get displayDateRangeWithPredictions() {
      return withPredictions;
    },
    get fullXDomain() {
      return withPredictions;
    },
  });

  // The tracks this chart draws. The face's chart window holds the tracks of every chart on the
  // face, so each chart picks its own out of it.
  const legend = $derived<LegendState>({
    iob: chartConfig?.showIob ?? false,
    cob: chartConfig?.showCob ?? false,
    basal: chartConfig?.showBasal ?? false,
    bolus: chartConfig?.showBolus ?? true,
    carbs: chartConfig?.showCarbs ?? true,
    deviceEvents: chartConfig?.showDeviceEvents ?? false,
    alarms: false,
    scheduledTrackers: chartConfig?.showTrackers ?? false,
    basalInjections: false,
    overrideSpans: false,
    profileSpans: false,
    activitySpans: false,
    pumpModes: false,
    expandedPumpModes: false,
    toggle() {},
  });
  const drawsOnBoard = $derived(legend.bolus || legend.carbs || legend.iob || legend.cob);
</script>

<GlucoseChartShell engine={view} {legend} heightClass="h-full" {glucoseUnits}>
  {#snippet tracks()}
    {#if chartConfig?.showBasal ?? false}
      <BasalTrack />
    {/if}
    <ThresholdRules />
    <GlucoseTrack showPoints={false} {lineColorMode} {lineColor} />
    {#if showPredictions}
      <PredictionTrack displayMode={predictionDisplayMode} enabled />
    {/if}
    {#if drawsOnBoard}
      <IobCobTrack />
    {/if}
    {#if chartConfig?.showDeviceEvents ?? false}
      <DeviceEventMarkers />
    {/if}
    {#if chartConfig?.showTrackers ?? false}
      <TrackerMarkers />
    {/if}
  {/snippet}
</GlucoseChartShell>
