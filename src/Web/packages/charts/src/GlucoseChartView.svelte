<!--
  The dashboard glucose chart drawn from a view: the plot with every track and marker, then
  the legend. Everything it shows comes in as props; what a click opens is the host's.
-->
<script lang="ts">
  import { relativeAge } from "@nocturne/ui/relative-time";
  import type { ComponentProps, Snippet } from "svelte";
  import GlucoseChartShell from "./GlucoseChartShell.svelte";
  import ChartLegend from "./ChartLegend.svelte";
  import ChartTooltip from "./ChartTooltip.svelte";
  import BasalTrack from "./tracks/BasalTrack.svelte";
  import SwimLaneTrack from "./tracks/SwimLaneTrack.svelte";
  import ThresholdRules from "./tracks/ThresholdRules.svelte";
  import TemporaryTargetTrack from "./tracks/TemporaryTargetTrack.svelte";
  import DataExclusionTrack from "./tracks/DataExclusionTrack.svelte";
  import GlucoseTrack from "./tracks/GlucoseTrack.svelte";
  import PredictionTrack from "./tracks/PredictionTrack.svelte";
  import IobCobTrack from "./tracks/IobCobTrack.svelte";
  import ChartHighlight from "./tracks/ChartHighlight.svelte";
  import DeviceEventMarkers from "./markers/DeviceEventMarkers.svelte";
  import SystemEventMarkers from "./markers/SystemEventMarkers.svelte";
  import TrackerMarkers from "./markers/TrackerMarkers.svelte";
  import BasalInjectionMarkers from "./markers/BasalInjectionMarkers.svelte";
  import type { MarkerClick } from "./marker-click.js";
  import BgCheckMarkers from "./markers/BgCheckMarkers.svelte";
  import NoteMarkers from "./markers/NoteMarkers.svelte";
  import FluidMarkers from "./markers/FluidMarkers.svelte";
  import { createLegendState } from "./legend-state.svelte.js";
  import { BasalDeliveryOrigin, LineColorMode, PredictionDisplayMode } from "./enums.js";
  import type { ChartInspector, LegendState } from "./context.svelte.js";
  import type { LegendToggle } from "./options.js";
  import type { ChartDataView } from "./view/chart-data-view.svelte.js";
  import type { PlotPadding } from "./view/plot-padding.js";
  import type { ChartFormat, GlucoseUnits } from "./format.js";
  import type { ChartLabels } from "./labels.js";
  import type { GlucoseLineAppearance, PredictionOptions } from "./options.js";
  import type { GlucoseRangePalette } from "./colors.js";
  import { forecastDotRadius, nightscoutTicks, sgvDotRadius } from "./view/nightscout-sizing.js";

  interface Props {
    view: ChartDataView;
    glucoseUnits: GlucoseUnits;
    /** The range palette the continuous glucose colours follow; the theme's own when omitted. */
    rangePalette?: GlucoseRangePalette;
    labels: ChartLabels;
    format: ChartFormat;
    /** The legend's toggles; the chart keeps its own when none is given. */
    legend?: LegendState;
    /** Legend toggles to leave out, for tracks the host has no data for. */
    omittedTracks?: readonly LegendToggle[];
    appearance?: GlucoseLineAppearance;
    /** Forecasts draw only when given and `show` is true. */
    predictions?: PredictionOptions;
    printing?: boolean;
    padding?: PlotPadding;
    /** A zoomed window inside the view's range. */
    brushDomain?: [Date, Date] | null;
    /** The plot box's height classes. */
    heightClass?: string;
    /** While false the plot's box is held empty, showing `placeholder`. */
    draw?: boolean;
    /**
     * Draws the plot in steps, the glucose first, each in the task this schedules, so that input is
     * answered between them; `placeholder` stays over the plot until the last. Without it the plot
     * is drawn at once. Returns a cancel.
     */
    scheduleStep?: (step: () => void) => () => void;
    /** Called once every track is drawn. */
    onDrawn?: () => void;
    plotWidth?: number;
    plotHeight?: number;
    /** The box `onGlucosePlot` measures from. */
    plotElement?: HTMLElement;
    inspection?: ChartInspector;
    onMarkerClick?: MarkerClick;
    timeHref?: (time: Date | undefined) => string;
    /** Shown in the plot's box until it is drawn. */
    placeholder?: Snippet;
    /** Between the plot and the legend, e.g. an overview strip. */
    belowPlot?: Snippet;
    /** Extra tooltip rows for the hovered time. */
    tooltipExtras?: Snippet<[{ time: Date }]>;
    /**
     * "nightscout" draws cgm-remote-monitor's focus chart: the Nightscout layout and track
     * variants, sized by its rules, and no legend.
     */
    variant?: "default" | "nightscout";
    /** False leaves the legend out, for a chart shown as a picture of one. */
    showLegend?: boolean;
    onGlucosePlot?: ComponentProps<typeof GlucoseChartShell>["onGlucosePlot"];
  }

  let {
    view,
    glucoseUnits,
    rangePalette,
    labels,
    format,
    legend: legendProp,
    omittedTracks = [],
    appearance = {},
    predictions,
    printing = false,
    padding,
    brushDomain = null,
    heightClass = "h-[400px] @md:h-[450px]",
    draw = true,
    scheduleStep,
    onDrawn,
    plotWidth = $bindable(0),
    plotHeight = $bindable(0),
    plotElement = $bindable(),
    inspection,
    onMarkerClick,
    timeHref,
    placeholder,
    belowPlot,
    tooltipExtras,
    variant = "default",
    showLegend = true,
    onGlucosePlot,
  }: Props = $props();

  const ownLegend = createLegendState();
  const legend = $derived(legendProp ?? ownLegend);

  const legendSystemEvents = $derived(
    view.displaySystemEvents.map((e) => ({ id: e.id, eventType: e.eventType, color: e.color }))
  );

  // The focus range Nightscout sizes its dots by: the window shown, forecast excluded.
  const focusMs = $derived.by(() => {
    const from = brushDomain?.[0] ?? view.displayDateRange.from;
    const to = brushDomain?.[1] ?? view.displayDateRange.to;
    return new Date(to).getTime() - new Date(from).getTime();
  });

  const hasUnsmoothed = $derived.by(() => {
    const from = brushDomain?.[0] ?? view.displayDateRange.from;
    const to = brushDomain?.[1] ?? view.displayDateRange.to;
    return view.glucoseData.some(
      (p) => p.unsmoothed !== undefined && p.time >= from && p.time <= to
    );
  });

  // Nightscout has no cone: that mode draws the main forecast's dots.
  const drawnPredictions = $derived(
    variant === "nightscout" && predictions?.displayMode === PredictionDisplayMode.Cone
      ? { ...predictions, displayMode: PredictionDisplayMode.Main }
      : predictions
  );

  const LAST_STEP = 4;
  let stepsDrawn = $state(0);
  const step = $derived(
    scheduleStep && !printing && variant === "default" ? stepsDrawn : LAST_STEP
  );
  $effect(() => {
    if (!draw) return;
    if (step >= LAST_STEP) return onDrawn?.();
    return scheduleStep?.(() => (stepsDrawn += 1));
  });
  const covered = $derived(placeholder !== undefined && step < LAST_STEP);

  const pumpModeAge = $derived(
    view.pumpModeLastKnownMills !== null
      ? relativeAge(view.pumpModeLastKnownMills, format.locale, { now: view.nowMinute })
      : undefined
  );

  const hasUnreportedBasal = $derived(
    legend.basal &&
      (view.staleBasalData != null ||
        view.basalData.some((p) => p.origin === BasalDeliveryOrigin.Inferred))
  );
</script>

<!-- The basal, mode and IOB/COB tracks take fixed shares of the height, so
     a 320px chart left them 38px, 13px and 58px tall on a phone: too little
     for their labels. 400px is what a portrait phone shows above the fold. -->
<div
  class={["relative", heightClass]}
  data-testid="glucose-plot"
  bind:this={plotElement}
  bind:clientWidth={plotWidth}
  bind:clientHeight={plotHeight}
>
  {#if draw}
    <div class={["h-full", covered && "invisible"]}>
      <GlucoseChartShell
        {view}
        {inspection}
        {legend}
        {glucoseUnits}
        {rangePalette}
        {labels}
        {format}
        {printing}
        {brushDomain}
        {padding}
        predictions={drawnPredictions}
        layoutMode={variant}
        {onGlucosePlot}
        timeAxisClass={variant === "nightscout" ? "fill-foreground" : undefined}
      >
        {#snippet tracks()}
          {#if variant === "nightscout"}
            <BasalTrack variant="nightscout" />
            <DataExclusionTrack />
            <ThresholdRules variant="nightscout" />
            <GlucoseTrack
              showLine={false}
              showPoints={true}
              lineColorMode={LineColorMode.Single}
              pointColorMode={LineColorMode.Threshold}
              pointRadius={sgvDotRadius(plotWidth, focusMs)}
              pointClass=""
              axisPlacement="inside-right"
              axisTicks={nightscoutTicks(glucoseUnits, view.thresholds)}
            />
            <PredictionTrack markStyle="dots" dotRadius={forecastDotRadius(plotWidth, focusMs)} />
            <IobCobTrack variant="nightscout" {onMarkerClick} />
            <DeviceEventMarkers {onMarkerClick} />
            <BgCheckMarkers {onMarkerClick} />
            <NoteMarkers {onMarkerClick} />
            <ChartHighlight />
          {:else}
            <!-- The tracks keep their order whatever the step: a later one draws over an earlier. -->
            {#if step >= 2}
              <BasalTrack />
              <SwimLaneTrack />
              <DataExclusionTrack />
            {/if}
            {#if step >= 1}
              <ThresholdRules />
            {/if}
            {#if step >= 2}
              <TemporaryTargetTrack />
            {/if}
            {#if step >= 1}
              <GlucoseTrack {...appearance} />
              <PredictionTrack />
            {/if}
            {#if step >= 3}
              <IobCobTrack {onMarkerClick} />
            {/if}
            {#if step >= LAST_STEP}
              <DeviceEventMarkers {onMarkerClick} />
              <SystemEventMarkers />
              <TrackerMarkers />
              <BasalInjectionMarkers {onMarkerClick} />
              <BgCheckMarkers {onMarkerClick} />
              <FluidMarkers />
              <NoteMarkers {onMarkerClick} />
              <ChartHighlight />
            {/if}
          {/if}
        {/snippet}
        {#snippet overlays()}
          <ChartTooltip {timeHref} {tooltipExtras} />
        {/snippet}
      </GlucoseChartShell>
    </div>
  {/if}
  {#if placeholder && (!draw || covered)}
    <div class="absolute inset-0">{@render placeholder()}</div>
  {/if}
</div>

{@render belowPlot?.()}

{#if variant === "default" && showLegend}
  <ChartLegend
    omitted={omittedTracks}
    {glucoseUnits}
    locale={format.locale}
    {labels}
    {printing}
    glucoseData={view.glucoseData}
    thresholds={view.thresholds}
    showBasal={legend.basal}
    showIob={legend.iob}
    showCob={legend.cob}
    showBolus={legend.bolus}
    showCarbs={legend.carbs}
    showPumpModes={legend.pumpModes}
    showAlarms={legend.alarms}
    showScheduledTrackers={legend.scheduledTrackers}
    showOverrideSpans={legend.overrideSpans}
    showProfileSpans={legend.profileSpans}
    showActivitySpans={legend.activitySpans}
    showUnsmoothed={legend.unsmoothed}
    onToggleBasal={() => legend.toggle("basal")}
    onToggleIob={() => legend.toggle("iob")}
    onToggleCob={() => legend.toggle("cob")}
    onToggleBolus={() => legend.toggle("bolus")}
    onToggleCarbs={() => legend.toggle("carbs")}
    onTogglePumpModes={() => legend.toggle("pumpModes")}
    onToggleAlarms={() => legend.toggle("alarms")}
    onToggleScheduledTrackers={() => legend.toggle("scheduledTrackers")}
    onToggleOverrideSpans={() => legend.toggle("overrideSpans")}
    onToggleProfileSpans={() => legend.toggle("profileSpans")}
    onToggleActivitySpans={() => legend.toggle("activitySpans")}
    onToggleUnsmoothed={() => legend.toggle("unsmoothed")}
    deviceEventMarkers={view.deviceEventMarkers}
    systemEvents={legendSystemEvents}
    pumpModeSpans={view.displayPumpModeSpans}
    scheduledTrackerMarkers={view.displayTrackerMarkers}
    currentPumpMode={view.currentPumpMode}
    currentPumpModeAge={pumpModeAge}
    uniquePumpModes={view.uniquePumpModes}
    expandedPumpModes={legend.expandedPumpModes}
    hasBgChecks={view.bgCheckMarkers.length > 0}
    {hasUnsmoothed}
    hasInvalidReadings={view.invalidGlucoseData.length > 0}
    hasExcludedTime={view.displayDataExclusionSpans.length > 0}
    {hasUnreportedBasal}
    hasBasalGap={legend.basal && view.basalGaps.length > 0}
    hasScheduledBasal={legend.basal && view.hasScheduledBasal}
    hasExtendedBolus={legend.basal && view.basalData.some((p) => p.extendedBolusRate != null)}
    onToggleExpandedPumpModes={() => legend.toggle("expandedPumpModes")}
  />
{/if}
