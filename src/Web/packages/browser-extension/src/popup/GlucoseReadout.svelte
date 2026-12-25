<script lang="ts">
  import GlucoseValueIndicator from "@nocturne/ui/ui/glucose-value-indicator.svelte";
  import {
    deltaColorClass,
    formatGlucoseDelta,
    formatGlucoseValue,
    getUnitLabel,
    glucoseTileVariant,
    isReadingStale,
    pastRangeText,
    shownDirection,
    type GlucoseUnits,
  } from "@nocturne/ui/glucose";
  import { relativeAge } from "@nocturne/ui/relative-time";
  import { formatCarbDisplay, formatInsulinDisplay } from "@nocturne/charts/core";
  import TrendArrow from "@nocturne/ui/ui/trend-arrow.svelte";
  import type { V4SummaryResponse } from "@nocturne/api-client";
  import { readingWithValue } from "../lib/reading";

  interface Props {
    summary: V4SummaryResponse;
    units: GlucoseUnits;
    /** By the server's clock. */
    now: number;
  }

  let { summary, units, now }: Props = $props();

  const reading = $derived(readingWithValue(summary));
  const isStale = $derived(isReadingStale(reading?.mills, now, summary.staleAfterMills));
  const word = $derived(pastRangeText(reading?.outsideSensorRange));
  const direction = $derived(shownDirection(reading?.direction, reading?.outsideSensorRange));
</script>

{#if reading}
  <div class="flex flex-col items-center gap-2 py-4">
    <div class="flex items-center gap-3">
      <GlucoseValueIndicator
        displayValue={word ?? formatGlucoseValue(reading.sgv, units)}
        variant={glucoseTileVariant(reading.status)}
        {isStale}
        size="lg"
      />
      {#if !isStale}
        <div class="flex items-center gap-1 {deltaColorClass(direction)}">
          {#if direction}
            <span class="inline-flex items-center"><TrendArrow {direction} size={24} /></span>
          {/if}
          <span class="text-xl font-medium">{formatGlucoseDelta(reading.delta, units, "en")}</span>
        </div>
      {/if}
    </div>
    <span class="text-xs text-muted-foreground">
      {relativeAge(reading.mills, navigator.language, { now })}{word
        ? ""
        : ` · ${getUnitLabel(units)}`}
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
