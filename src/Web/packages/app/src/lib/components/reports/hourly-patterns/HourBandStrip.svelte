<!--
  A thin horizontal read of one hour's bands, beside the figures that state them.
  The bar is hidden from assistive technology; a short summary names each band's share.
  A band whose edges the API did not send has no name, so the summary leaves it out.
-->
<script lang="ts">
  import type { ExtendedTimeInRangePercentages, GlycemicThresholds } from "#lib/api/index.js";
  import { bgLabel, wholePercent } from "#lib/utils/formatting.js";
  import { hourlyBandSeries } from "../hourly-bands";
  import ChartSummary from "#lib/components/charts/ChartSummary.svelte";

  interface Props {
    bands?: ExtendedTimeInRangePercentages;
    /** The report's thresholds, which name each band in the summary. */
    thresholds?: GlycemicThresholds;
  }

  let { bands, thresholds }: Props = $props();

  const segments = $derived(
    hourlyBandSeries(thresholds).map((s) => ({
      key: s.key,
      label: s.label,
      color: s.color,
      share: bands?.[s.key] ?? 0,
    }))
  );
  const shares = $derived(
    segments
      .filter((segment) => segment.share > 0 && segment.label)
      .map((segment) => `${segment.label} ${wholePercent(segment.share)}`)
      .join(", ")
  );
</script>

{#if shares}
  <ChartSummary text={`Share of readings by range, in ${bgLabel()}: ${shares}.`} />
{/if}
<div
  class="flex h-1.5 w-full gap-px overflow-hidden rounded-full bg-muted forced-colors:border print:[print-color-adjust:exact]"
  aria-hidden="true"
>
  {#each segments as segment (segment.key)}
    {#if segment.share > 0}
      <span
        class="h-full w-(--share) bg-(--band) color-key"
        style:--share="{segment.share}%"
        style:--band={segment.color}
      ></span>
    {/if}
  {/each}
</div>
