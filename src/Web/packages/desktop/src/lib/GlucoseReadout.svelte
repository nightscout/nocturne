<script lang="ts">
  import GlucoseValueIndicator from "@nocturne/ui/ui/glucose-value-indicator.svelte";
  import {
    formatGlucoseValue,
    formatGlucoseDelta,
    deltaColorClass,
    getUnitLabel,
    glucoseTileVariant,
    isReadingStale,
    pastRangeText,
    shownDirection,
    type GlucoseUnits,
  } from "@nocturne/ui/glucose";
  import { relativeAge } from "@nocturne/ui/relative-time";
  import TrendArrow from "@nocturne/ui/ui/trend-arrow.svelte";
  import type { Reading } from "#lib/glucose-types.js";

  let { reading, units, now }: { reading: Reading; units: GlucoseUnits; now: number } = $props();

  const isStale = $derived(isReadingStale(reading.mills, now, reading.staleAfterMills));
  const word = $derived(pastRangeText(reading.outsideSensorRange));
  const displayBG = $derived(word ?? formatGlucoseValue(reading.sgvMgdl, units));
  const direction = $derived(shownDirection(reading.direction, reading.outsideSensorRange));
  const displayDelta = $derived(formatGlucoseDelta(reading.deltaMgdl, units, "en"));

  const timeAgo = $derived(relativeAge(reading.mills, navigator.language, { now }));
</script>

<div class="flex flex-col items-center gap-2 py-4">
  <div class="flex items-center gap-3">
    <GlucoseValueIndicator
      displayValue={displayBG}
      variant={glucoseTileVariant(reading.status)}
      {isStale}
      size="lg"
    />
    {#if !isStale}
      <div class="flex items-center gap-1 {deltaColorClass(direction)}">
        {#if direction}
          <span class="inline-flex items-center"><TrendArrow {direction} size={24} /></span>
        {/if}
        <span class="text-xl font-medium">{displayDelta}</span>
      </div>
    {/if}
  </div>
  <span class="text-muted-foreground text-xs">
    {timeAgo}{word ? "" : ` · ${getUnitLabel(units)}`}
  </span>
</div>
