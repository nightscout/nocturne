<!--
  A thin horizontal read of one hour's bands, beside the figures that state them.
  The bar is hidden from assistive technology; a short summary names each band's share.
-->
<script lang="ts">
  import type { ExtendedTimeInRangePercentages } from "#lib/api/index.js";
  import { hourlyBandSeries } from "../hourly-bands";
  import ChartSummary from "#lib/components/charts/ChartSummary.svelte";

  interface Props {
    bands?: ExtendedTimeInRangePercentages;
  }

  let { bands }: Props = $props();

  const segments = $derived(
    hourlyBandSeries().map((s) => ({
      key: s.key,
      label: s.label,
      color: s.color,
      share: bands?.[s.key] ?? 0,
    }))
  );
  const shares = $derived(
    segments
      .filter((segment) => segment.share > 0)
      .map((segment) => `${segment.label} ${Math.round(segment.share)}%`)
      .join(", ")
  );
</script>

<ChartSummary text={`Share of readings by range: ${shares}.`} />
<div
  class="flex h-1.5 w-full gap-px overflow-hidden rounded-full bg-muted print:[print-color-adjust:exact]"
  aria-hidden="true"
>
  {#each segments as segment (segment.key)}
    {#if segment.share > 0}
      <span
        class="h-full w-(--share) bg-(--band)"
        style:--share="{segment.share}%"
        style:--band={segment.color}
      ></span>
    {/if}
  {/each}
</div>
