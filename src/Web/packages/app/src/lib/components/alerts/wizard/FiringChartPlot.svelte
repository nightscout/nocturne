<script lang="ts">
  import { AlertReplayEventKind, type AlertRuleSeverity } from "@nocturne/api-client";
  import { createChartDataEngine } from "#lib/components/dashboard/glucose-chart/engine/chart-data-engine.svelte.js";
  import GlucoseChartShell from "#lib/components/dashboard/glucose-chart/GlucoseChartShell.svelte";
  import {
    GlucoseTrack,
    BasalTrack,
    IobCobTrack,
    ThresholdRules,
    ChartTooltip,
  } from "@nocturne/charts";
  import { Skeleton } from "#lib/components/ui/skeleton/index.js";
  import ReplayOverlay from "../ReplayOverlay.svelte";
  import { legendForRules } from "../replaySeries";
  import type { ConditionNode } from "../types";

  interface Props {
    /** When the alert would have started. */
    at: Date;
    kind: AlertReplayEventKind;
    severity: AlertRuleSeverity;
    /** The alert's condition, which decides the series drawn beside glucose. */
    condition: ConditionNode;
  }

  let { at, kind, severity, condition }: Props = $props();

  const HOURS_BEFORE = 3;
  const HOURS_AFTER = 2;
  const HOUR_MS = 60 * 60 * 1000;

  const legend = $derived(legendForRules([condition]));
  const marker = $derived({
    ev: { at: at.toISOString(), severity, kind, ruleId: "draft" },
    tMs: at.getTime(),
  });

  // The caller mounts this once per time, so the window is read once.
  // svelte-ignore state_referenced_locally
  const engine = createChartDataEngine({
    dateRange: {
      from: new Date(at.getTime() - HOURS_BEFORE * HOUR_MS),
      to: new Date(Math.min(at.getTime() + HOURS_AFTER * HOUR_MS, Date.now())),
    },
    enablePredictions: false,
  });
</script>

<GlucoseChartShell
  {engine}
  {legend}
  heightClass="h-[220px]"
  padding={{ left: 40, right: 12, top: 8, bottom: 30 }}
>
  {#snippet tracks()}
    <BasalTrack />
    <ThresholdRules />
    <GlucoseTrack />
    <IobCobTrack />
    <ReplayOverlay firedMarkers={[marker]} currentDate={at} />
  {/snippet}
  {#snippet overlays()}
    <ChartTooltip />
  {/snippet}
</GlucoseChartShell>
{#if engine.serverChartData === null && engine.chartDataError === null}
  <Skeleton class="absolute inset-1 rounded-sm" />
{/if}
