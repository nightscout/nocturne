<!--
  Time in each glucose range as one stacked bar, in the distribution's colours and textures. Its name states every
  band's figure, so no range is read by colour alone; hatched, and named so, when the period has too little data.
-->
<script lang="ts">
  import type { TimeInRangePercentages } from "@nocturne/api-client";
  import TIRStackedChart from "#lib/components/reports/TIRStackedChart.svelte";
  import { textureBackground } from "@nocturne/charts/core";
  import WhenNear from "./WhenNear.svelte";
  import { rangesLabel } from "./review-phrases.svelte.js";

  interface Props {
    percentages: TimeInRangePercentages;
    /** Hatched when the period does not meet the reliability criteria. */
    reliable: boolean;
    class?: string;
  }

  const { percentages, reliable, class: className = "" }: Props = $props();

  const hatch = $derived(reliable ? null : textureBackground("limited-data"));
</script>

<div
  role="img"
  aria-label={rangesLabel(percentages, reliable)}
  class="relative h-4 min-w-0 {className}"
  data-testid="review-bar"
  data-hatched={hatch ? "" : undefined}
>
  <WhenNear class="size-full">
    <TIRStackedChart {percentages} orientation="horizontal" compact showLabels={false} />
  </WhenNear>
  {#if hatch}
    <div
      aria-hidden="true"
      class="pointer-events-none absolute inset-0 bg-(image:--hatch) bg-size-(--hatch-size)"
      style:--hatch={hatch.image}
      style:--hatch-size={hatch.size}
    ></div>
  {/if}
</div>
