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
  } from "@nocturne/charts";
  import { ChartColorMode, PredictionDisplayMode, type ClockChartConfig } from "#lib/api/index.js";
  import { getClockFaceDataSource, type ClockDefaults } from "./clock-face-data.svelte";
  import { isStringEnumMember } from "#lib/utils/type-guards.js";

  interface Props {
    chartConfig: ClockChartConfig | undefined;
    hours: number | undefined;
    glucoseUnits: GlucoseUnits;
    /** What the chart draws for a setting its config does not name. */
    defaults: ClockDefaults;
  }

  let { chartConfig, hours, glucoseUnits, defaults }: Props = $props();

  const source = getClockFaceDataSource();
  const HOUR_MS = 60 * 60 * 1000;

  const now = new Now(30_000);

  const nowMinute = $derived(Math.floor(now.current / 60000) * 60000);
  const predictionMinutes = $derived(
    chartConfig?.predictionMinutes ?? defaults.chart.predictionMinutes
  );
  const predictionDisplayMode = $derived.by(() => {
    const named = chartConfig?.predictionDisplayMode;
    if (isStringEnumMember(PredictionDisplayMode, named)) return named;
    const served = defaults.chart.predictionDisplayMode;
    return isStringEnumMember(PredictionDisplayMode, served) ? served : undefined;
  });
  const lineColorMode = $derived.by(() => {
    const named = chartConfig?.lineColorMode;
    if (isStringEnumMember(ChartColorMode, named)) return named;
    const served = defaults.chart.lineColorMode;
    return isStringEnumMember(ChartColorMode, served) ? served : undefined;
  });
  const lineColor = $derived(chartConfig?.lineColor ?? defaults.chart.lineColor);
  const lookbackHours = $derived(hours || defaults.hours);
  const showPredictions = $derived(
    (chartConfig?.showPredictions ?? defaults.chart.showPredictions) && source.predictions !== null
  );
  const predictions = $derived({
    show: showPredictions,
    displayMode: predictionDisplayMode ?? PredictionDisplayMode.Cone,
    enabled: true,
  });
  const displayDateRange = $derived({
    from: new Date(nowMinute - lookbackHours * HOUR_MS),
    to: new Date(nowMinute),
  });
  const withPredictions = $derived({
    from: displayDateRange.from,
    to: showPredictions ? new Date(nowMinute + predictionMinutes * 60 * 1000) : displayDateRange.to,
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
    // Not over a chart that is drawn: a failed poll keeps the last answer on screen.
    get chartDataError() {
      return source.chart === null ? source.chartError : null;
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
    iob: chartConfig?.showIob ?? defaults.chart.showIob,
    cob: chartConfig?.showCob ?? defaults.chart.showCob,
    basal: chartConfig?.showBasal ?? defaults.chart.showBasal,
    bolus: chartConfig?.showBolus ?? defaults.chart.showBolus,
    carbs: chartConfig?.showCarbs ?? defaults.chart.showCarbs,
    deviceEvents: chartConfig?.showDeviceEvents ?? defaults.chart.showDeviceEvents,
    alarms: false,
    scheduledTrackers: chartConfig?.showTrackers ?? defaults.chart.showTrackers,
    basalInjections: false,
    overrideSpans: false,
    profileSpans: false,
    activitySpans: false,
    pumpModes: false,
    expandedPumpModes: false,
    toggle() {},
  });
  const showAxes = $derived(!chartConfig?.asBackground);
  const drawsOnBoard = $derived(legend.bolus || legend.carbs || legend.iob || legend.cob);
</script>

<GlucoseChartShell
  engine={view}
  {legend}
  {predictions}
  heightClass="h-full"
  {glucoseUnits}
  errorPlacement={chartConfig?.asBackground ? "bottom" : "center"}
  showTimeAxis={showAxes}
>
  {#snippet tracks()}
    {#if legend.basal}
      <BasalTrack showAxis={showAxes} />
    {/if}
    <ThresholdRules />
    <GlucoseTrack showAxis={showAxes} showPoints={false} {lineColorMode} {lineColor} />
    <PredictionTrack />
    {#if drawsOnBoard}
      <IobCobTrack showAxis={showAxes} />
    {/if}
    {#if legend.deviceEvents}
      <DeviceEventMarkers />
    {/if}
    {#if legend.scheduledTrackers}
      <TrackerMarkers showTime={showAxes} />
    {/if}
  {/snippet}
</GlucoseChartShell>
