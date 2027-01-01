<script lang="ts">
  /**
   * One window's chart. The caller mounts it once per window, so the engine is made once, in this
   * script.
   */
  import { page } from "$app/state";
  import type { Snippet } from "svelte";
  import { createChartDataEngine } from "#lib/components/dashboard/glucose-chart/engine/chart-data-engine.svelte.js";
  import ChartAccessNote from "#lib/components/dashboard/glucose-chart/ChartAccessNote.svelte";
  import GlucoseChartShell from "#lib/components/dashboard/glucose-chart/GlucoseChartShell.svelte";
  import {
    BasalTrack,
    ChartTooltip,
    GlucoseTrack,
    IobCobTrack,
    SensorErrorSwatch,
    ThresholdRules,
    UnsmoothedSwatch,
    createLegendState,
    type LegendState,
  } from "@nocturne/charts";
  import {
    basalMayBeHidden,
    glucoseChartLabels,
  } from "#lib/components/dashboard/glucose-chart/chart-labels.svelte.js";
  import { chartShowUnsmoothed } from "#lib/stores/appearance-store.svelte.js";
  import { chartTimeHref } from "#lib/components/dashboard/glucose-chart/day-in-review.js";
  import { cn } from "#lib/utils/index.js";

  interface Props {
    class?: string;
    from: Date;
    to: Date;
    /**
     * Basal above the glucose track and IOB/COB below it. Without them glucose takes the full
     * height.
     */
    insulin?: boolean;
    selectionDomain?: [Date, Date] | null;
    onSelectionChange?: (domain: [Date, Date] | null) => void;
    /** Drawn behind the glucose trace. */
    under?: Snippet;
    /** Drawn over the glucose trace. */
    over?: Snippet;
    /** Called once the chart's read has finished, with data or with an error. */
    onSettled?: () => void;
    /**
     * More items for the key under the chart, which names the invalid readings itself when there
     * are any.
     */
    key?: Snippet;
  }

  let {
    class: className,
    from,
    to,
    insulin = true,
    selectionDomain,
    onSelectionChange,
    under,
    over,
    onSettled,
    key,
  }: Props = $props();

  // The tracks and the tooltip read their visibility from the legend. This chart has none to toggle,
  // so both are fixed but for the unsmoothed values, which follow the viewer's setting.
  const EVERYTHING = createLegendState(chartShowUnsmoothed);
  const GLUCOSE_ONLY: LegendState = {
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
    get unsmoothed() {
      return chartShowUnsmoothed.current;
    },
    toggle: () => {},
  };

  // svelte-ignore state_referenced_locally
  const engine = createChartDataEngine({
    dateRange: { from, to },
    enablePredictions: false,
    onSettled,
  });

  const hasUnsmoothed = $derived(
    chartShowUnsmoothed.current && engine.glucoseData.some((p) => p.unsmoothed !== undefined)
  );
</script>

<div class={cn("h-64 w-full", className)}>
  <GlucoseChartShell
    {engine}
    heightClass="h-64"
    basalHidden={basalMayBeHidden(page.data)}
    legend={insulin ? EVERYTHING : GLUCOSE_ONLY}
    {selectionDomain}
    {onSelectionChange}
  >
    {#snippet tracks(_ctx)}
      {@render under?.()}
      <ThresholdRules />
      <GlucoseTrack />
      {#if insulin}
        <BasalTrack />
        <IobCobTrack />
      {/if}
      {@render over?.()}
    {/snippet}
    {#snippet overlays(_ctx)}
      <ChartTooltip timeHref={chartTimeHref()} />
    {/snippet}
  </GlucoseChartShell>
</div>
{#if insulin}
  <ChartAccessNote view={engine} />
{/if}
{#if engine.invalidGlucoseData.length > 0 || hasUnsmoothed || key}
  <div class="flex flex-wrap justify-center gap-x-4 gap-y-1 pt-2 text-xs text-muted-foreground">
    {#if engine.invalidGlucoseData.length > 0}
      <span class="flex items-center gap-1">
        <SensorErrorSwatch />{glucoseChartLabels().sensorError}
      </span>
    {/if}
    {#if hasUnsmoothed}
      <span class="flex items-center gap-1">
        <UnsmoothedSwatch />{glucoseChartLabels().unsmoothed}
      </span>
    {/if}
    {@render key?.()}
  </div>
{/if}
