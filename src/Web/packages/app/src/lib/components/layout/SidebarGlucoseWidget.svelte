<script lang="ts">
  import { resolve } from "$app/paths";
  import { tryGetRealtimeStore } from "#lib/stores/realtime-store.svelte.js";
  import { GLUCOSE_WINDOW_HOURS } from "#lib/stores/initial-reads.js";
  import { formatGlucoseDelta, relativeAge } from "#lib/utils/formatting.js";
  import { shownGlucose, shownTrend } from "#lib/utils/shown-glucose.svelte.js";
  import { deltaColorClass } from "@nocturne/ui/glucose";
  import {
    chartLineColor,
    chartLineColorMode,
    glucoseUnits,
  } from "#lib/stores/appearance-store.svelte.js";
  import { GlucoseUnavailable, GlucoseValueIndicator } from "#lib/components/shared/index.js";
  import { createChartDataEngine } from "#lib/components/dashboard/glucose-chart/engine/chart-data-engine.svelte.js";
  import GlucoseChartShell from "#lib/components/dashboard/glucose-chart/GlucoseChartShell.svelte";
  import { GlucoseTrack, ThresholdRules } from "@nocturne/charts";
  import TrendArrow from "@nocturne/ui/ui/trend-arrow.svelte";
  import {
    displayedGlucose,
    isShownReadingStale,
  } from "#lib/stores/current-glucose-status.svelte.js";
  import { serverTime } from "#lib/stores/server-clock.svelte.js";
  import { getGlucoseTileVariant } from "#lib/utils/glucose-status.js";

  const realtimeStore = tryGetRealtimeStore();

  // Engine for the sidebar chart: no predictions, no inspection, no request of its own; the store starts with its window
  const sidebarEngine = createChartDataEngine({
    enablePredictions: false,
    focusHours: GLUCOSE_WINDOW_HOURS,
    dataWindow: "display",
    glucoseSource: "realtime",
  });

  // Glucose-only layout — no space reserved for basal/IOB/swim lanes
  const sidebarLegend = {
    iob: false,
    cob: false,
    basal: false,
    bolus: false,
    carbs: false,
    deviceEvents: false,
    alarms: false,
    scheduledTrackers: false,
    basalInjections: false,
    overrideSpans: false,
    profileSpans: false,
    activitySpans: false,
    pumpModes: false,
    expandedPumpModes: false,
    toggle(_key: string) {},
  };

  // Collapsed state needs basic BG info
  const glucose = displayedGlucose(realtimeStore);
  const value = $derived(glucose.value);
  const tileVariant = $derived(getGlucoseTileVariant(glucose.status));
  const isStale = $derived(isShownReadingStale(realtimeStore, glucose));

  const isDisconnected = $derived(realtimeStore?.connectionUnavailable ?? false);
  const isLoading = $derived(
    value === null && (realtimeStore?.awaitsFirstRead("glucose") ?? false)
  );
  const units = $derived(glucoseUnits.current);
  const displayBG = $derived(
    value === null ? "\u2014" : shownGlucose(value, glucose.outsideSensorRange, units)
  );

  const trend = $derived(shownTrend(glucose, isStale));
  const readingAge = $derived(
    relativeAge(glucose.mills, { now: serverTime(realtimeStore?.now ?? Date.now()) })
  );
  const displayDelta = $derived(formatGlucoseDelta(trend?.change, units));
  const hasData = $derived(value !== null);
</script>

<!-- Expanded state -->
<div class="group-data-[collapsible=icon]:hidden">
  <div class="flex flex-col justify-center gap-2">
    <div class="first-reading flex items-center justify-center gap-2">
      {#if !hasData && !isLoading}
        <GlucoseUnavailable
          class="sr-only"
          refused={glucose.readRefused}
          failed={glucose.readFailed}
          empty="No glucose reading"
        />
      {/if}
      <GlucoseValueIndicator
        displayValue={displayBG}
        variant={tileVariant}
        {isLoading}
        {isStale}
        {isDisconnected}
        size="lg"
        class="text-lg"
      />
      {#if hasData}
        <div class="flex flex-col items-center gap-0.5">
          {#if trend}
            <div class="flex items-center gap-0.5 {deltaColorClass(trend.direction)}">
              {#if trend.direction !== null}
                <TrendArrow direction={trend.direction} size={16} />
              {/if}
              {#if trend.change !== null}
                <span class="text-sm font-medium">{displayDelta}</span>
              {/if}
            </div>
          {/if}
          <span class="text-2xs text-muted-foreground leading-tight">
            {readingAge}
          </span>
        </div>
      {/if}
    </div>
    <div class="px-2 border border-sidebar-border hover:border-sidebar-ring rounded">
      <a href={resolve("")}>
        <GlucoseChartShell
          engine={sidebarEngine}
          legend={sidebarLegend}
          heightClass="h-[120px]"
          showTimeAxis={false}
          padding={{ left: 0, right: 0, top: 8, bottom: 0 }}
        >
          {#snippet tracks(_ctx)}
            <ThresholdRules />
            <!-- The density heuristic would show a dot per reading now that the
                 series is the displayed window rather than the 48-hour buffer.
                 A 120px sparkline reads as a line. -->
            <GlucoseTrack
              showAxis={false}
              showPoints={false}
              lineColorMode={chartLineColorMode.current}
              lineColor={chartLineColor.current}
            />
          {/snippet}
        </GlucoseChartShell>
      </a>
    </div>
  </div>
</div>

<!-- Collapsed state: BG + small arrow + delta -->
<div class="first-reading hidden group-data-[collapsible=icon]:flex flex-col items-center gap-0.5">
  {#if !hasData && !isLoading}
    <GlucoseUnavailable
      class="sr-only"
      refused={glucose.readRefused}
      failed={glucose.readFailed}
      empty="No glucose reading"
    />
  {/if}
  <GlucoseValueIndicator
    displayValue={displayBG}
    variant={tileVariant}
    {isLoading}
    {isStale}
    {isDisconnected}
    size="xs"
    class="text-lg"
  />
  {#if trend}
    <div class="flex items-center gap-0.5 {deltaColorClass(trend.direction)}">
      {#if trend.direction !== null}
        <TrendArrow direction={trend.direction} size={12} />
      {/if}
      {#if trend.change !== null}
        <span class="text-2xs font-medium">{displayDelta}</span>
      {/if}
    </div>
  {/if}
</div>
