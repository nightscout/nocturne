<script lang="ts">
  import type { ComponentProps } from "svelte";
  import type { ChartDataView } from "@nocturne/charts";
  import { page } from "$app/state";
  import { basalMayBeHidden } from "#lib/components/dashboard/glucose-chart/chart-labels.svelte.js";
  import GlucoseChartShell from "#lib/components/dashboard/glucose-chart/GlucoseChartShell.svelte";
  import {
    GlucoseTrack,
    BasalTrack,
    IobCobTrack,
    ThresholdRules,
    ChartTooltip,
  } from "@nocturne/charts";
  import { Skeleton } from "#lib/components/ui/skeleton/index.js";
  import ReplayOverlay from "./ReplayOverlay.svelte";

  interface Props {
    range: { from: Date; to: Date };
    /** Builds the chart for the window; called once, when this is mounted. */
    chartEngine: (options: {
      range: { from: Date; to: Date };
      onSettled: () => void;
    }) => ChartDataView;
    /** Called once the chart's read has finished; `failed` is true when it ended in an error. */
    onSettled?: (failed: boolean) => void;
    heightClass: string;
    padding?: ComponentProps<typeof GlucoseChartShell>["padding"];
    legend: ComponentProps<typeof GlucoseChartShell>["legend"];
    onSelectionChange?: ComponentProps<typeof GlucoseChartShell>["onSelectionChange"];
    overlay: ComponentProps<typeof ReplayOverlay>;
    tooltip?: ComponentProps<typeof ChartTooltip>;
    /** Covers the chart until its read finishes. */
    skeleton?: boolean;
  }

  let {
    range,
    chartEngine,
    onSettled,
    heightClass,
    padding,
    legend,
    onSelectionChange,
    overlay,
    tooltip = {},
    skeleton = false,
  }: Props = $props();

  // The caller mounts this once per window, so the engine is made once.
  // svelte-ignore state_referenced_locally
  const engine: ChartDataView = chartEngine({
    range,
    onSettled: () => onSettled?.(engine.chartDataError !== null),
  });
</script>

<GlucoseChartShell
  basalHidden={basalMayBeHidden(page.data)}
  {engine}
  {legend}
  {heightClass}
  {padding}
  {onSelectionChange}
>
  {#snippet tracks()}
    <BasalTrack />
    <ThresholdRules />
    <GlucoseTrack />
    <IobCobTrack />
    <ReplayOverlay {...overlay} />
  {/snippet}
  {#snippet overlays()}
    <ChartTooltip {...tooltip} />
  {/snippet}
</GlucoseChartShell>
{#if skeleton && engine.serverChartData === null && engine.chartDataError === null}
  <Skeleton class="absolute inset-1 rounded-sm" />
{/if}
