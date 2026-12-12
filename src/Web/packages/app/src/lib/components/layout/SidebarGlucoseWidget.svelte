<script lang="ts">
  import { resolve } from "$app/paths";
  import { tryGetRealtimeStore } from "#lib/stores/realtime-store.svelte.js";
  import { GLUCOSE_WINDOW_HOURS } from "#lib/stores/initial-reads.js";
  import { STALE_THRESHOLD_MS } from "@nocturne/charts/core";
  import { formatGlucoseValue, formatGlucoseDelta } from "#lib/utils/formatting.js";
  import { deltaColorClass, trendAngle } from "@nocturne/ui/glucose";
  import {
    chartLineColor,
    chartLineColorMode,
    glucoseUnits,
  } from "#lib/stores/appearance-store.svelte.js";
  import { GlucoseValueIndicator } from "#lib/components/shared/index.js";
  import { createChartDataEngine } from "#lib/components/dashboard/glucose-chart/engine/chart-data-engine.svelte.js";
  import GlucoseChartShell from "#lib/components/dashboard/glucose-chart/GlucoseChartShell.svelte";
  import { GlucoseTrack, ThresholdRules } from "@nocturne/charts";
  import { Tween, prefersReducedMotion } from "svelte/motion";
  import { cubicOut } from "svelte/easing";
  import ArrowRight from "@lucide/svelte/icons/arrow-right";
  import { displayedGlucose } from "#lib/stores/current-glucose-status.svelte.js";
  import { getGlucoseTileVariant } from "#lib/utils/glucose-status.js";
  import { glucoseReadingText } from "#lib/utils/glucose-reading-text.svelte.js";
  import { GlucoseStatus } from "@nocturne/api-client";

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
  const lastUpdated = $derived(realtimeStore?.lastUpdated ?? 0);
  const tileVariant = $derived(getGlucoseTileVariant(glucose.status));
  const now = $derived(realtimeStore?.now ?? Date.now());
  const isStale = $derived(now - lastUpdated > STALE_THRESHOLD_MS);

  const isDisconnected = $derived(realtimeStore?.connectionUnavailable ?? false);
  const isLoading = $derived(value === null && !(realtimeStore?.currentReadingLoaded ?? true));
  const units = $derived(glucoseUnits.current);
  const displayBG = $derived(value === null ? "—" : formatGlucoseValue(value, units));
  // The sidebar names only a reading out of range; the tile's colour already says in range.
  const rangeLabel = $derived(
    glucose.status === GlucoseStatus.InRange
      ? undefined
      : glucoseReadingText(glucose, units, !isLoading && !isStale && !isDisconnected).rangeLabel
  );

  // Trend metadata
  const bgDelta = $derived(glucose.bgDelta);
  const direction = $derived(glucose.direction);
  const timeSinceReading = $derived(realtimeStore?.timeSinceReading ?? "");
  const displayDelta = $derived(formatGlucoseDelta(bgDelta, units));
  const hasData = $derived(value !== null);

  // Smoothly animate the trend arrow rotation
  const arrowAngle = Tween.of(() => trendAngle(bgDelta ?? 0), {
    // Reactive, so toggling the OS setting takes effect without a reload.
    duration: prefersReducedMotion.current ? 0 : 600,
    easing: cubicOut,
  });
</script>

<!-- Expanded state -->
<div class="group-data-[collapsible=icon]:hidden">
  <div class="flex flex-col justify-center gap-2">
    <div class="flex items-center justify-center gap-2">
      {#if !hasData && !isLoading}
        <span class="sr-only">No glucose reading</span>
      {/if}
      <GlucoseValueIndicator
        displayValue={displayBG}
        variant={tileVariant}
        {isLoading}
        {isStale}
        {isDisconnected}
        {rangeLabel}
        size="lg"
        class="text-lg"
      />
      {#if hasData && !isStale}
        <div class="flex flex-col items-center gap-0.5">
          {#if bgDelta !== null}
            <div class="flex items-center gap-0.5 {deltaColorClass(direction)}">
              <ArrowRight
                class="size-4 rotate-(--arrow-angle)"
                style="--arrow-angle: {arrowAngle.current}deg"
              />
              <span class="text-sm font-medium">{displayDelta}</span>
            </div>
          {/if}
          <span class="text-2xs text-muted-foreground leading-tight">
            {timeSinceReading}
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
<div class="hidden group-data-[collapsible=icon]:flex flex-col items-center gap-0.5">
  {#if !hasData && !isLoading}
    <span class="sr-only">No glucose reading</span>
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
  {#if rangeLabel}
    <span class="text-2xs font-semibold leading-tight text-center">{rangeLabel}</span>
  {/if}
  {#if hasData && !isStale && bgDelta !== null}
    <div class="flex items-center gap-0.5 {deltaColorClass(direction)}">
      <ArrowRight
        class="size-3 rotate-(--arrow-angle)"
        style="--arrow-angle: {arrowAngle.current}deg"
      />
      <span class="text-2xs font-medium">{displayDelta}</span>
    </div>
  {/if}
</div>
