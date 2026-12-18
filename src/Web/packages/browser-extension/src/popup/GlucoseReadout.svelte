<script lang="ts">
  import GlucoseValueIndicator from "@nocturne/ui/ui/glucose-value-indicator.svelte";
  import {
    deltaColorClass,
    formatGlucoseDelta,
    formatGlucoseValue,
    getUnitLabel,
    glucoseTileVariant,
    trendAngle,
    type GlucoseUnits,
  } from "@nocturne/ui/glucose";
  import { relativeAge } from "@nocturne/ui/relative-time";
  import { formatCarbDisplay, formatInsulinDisplay } from "@nocturne/charts/core";
  import ArrowRight from "@lucide/svelte/icons/arrow-right";
  import type { V4SummaryResponse } from "@nocturne/api-client";

  let { summary, units, now }: { summary: V4SummaryResponse; units: GlucoseUnits; now: number } = $props();

  // The web app's staleness threshold, so both agree on "old".
  const STALE_THRESHOLD_MS = 10 * 60 * 1000;

  const reading = $derived(summary.current);
  const isStale = $derived(reading?.mills == null || now - reading.mills > STALE_THRESHOLD_MS);
  const delta = $derived(reading?.delta ?? 0);
  const direction = $derived(reading?.direction ?? "Flat");
</script>

{#if reading?.sgv != null && reading.mills != null}
  <div class="flex flex-col items-center gap-2 py-4">
    <div class="flex items-center gap-3">
      <GlucoseValueIndicator
        displayValue={formatGlucoseValue(reading.sgv, units)}
        variant={glucoseTileVariant(reading.status)}
        {isStale}
        size="lg"
      />
      {#if !isStale}
        <div class="flex items-center gap-1 {deltaColorClass(direction)}">
          <ArrowRight class="size-6 rotate-(--trend-angle)" style="--trend-angle: {trendAngle(delta)}deg" />
          <span class="text-xl font-medium">{formatGlucoseDelta(delta, units, "en")}</span>
        </div>
      {/if}
    </div>
    <span class="text-xs text-muted-foreground">
      {relativeAge(reading.mills, navigator.language, { now })} · {getUnitLabel(units)}
    </span>
    {#if summary.iobKnown || summary.cobKnown}
      <span class="text-xs text-muted-foreground">
        {#if summary.iobKnown}IOB {formatInsulinDisplay(summary.iob)} U{/if}
        {#if summary.iobKnown && summary.cobKnown}·{/if}
        {#if summary.cobKnown}COB {formatCarbDisplay(summary.cob)} g{/if}
      </span>
    {/if}
  </div>
{:else}
  <p class="py-4 text-center text-sm text-muted-foreground">No recent glucose reading.</p>
{/if}
