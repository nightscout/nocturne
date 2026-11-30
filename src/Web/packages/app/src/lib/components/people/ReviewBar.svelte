<!--
  Time in each glucose range as one stacked bar, in the distribution's colours and textures. Its name states every
  band's figure, so no range is read by colour alone; hatched, and named so, when the period has too little data.
  A tooltip over the bar and the figure before it (`children`) lists every band with its range. It shows on hover
  only: the bar's name gives a screen reader the figures, and a tab stop in each of 300 rows would cost more than it
  gives. The group is above the person's link to take the hover, so `onclick` is how a click on it still opens them.
-->
<script lang="ts">
  import type { Snippet } from "svelte";
  import type { TenantReviewThresholds, TimeInRangePercentages } from "@nocturne/api-client";
  import TIRStackedChart from "#lib/components/reports/TIRStackedChart.svelte";
  import * as Tooltip from "#lib/components/ui/tooltip/index.js";
  import { textureBackground } from "@nocturne/charts/core";
  import { mergeProps } from "bits-ui";
  import WhenNear from "./WhenNear.svelte";
  import { rangeBandLines, rangesLabel, type RangeBandKey } from "./review-phrases.svelte.js";

  interface Props {
    percentages: TimeInRangePercentages;
    /** The band edges the figures were measured against. */
    thresholds: TenantReviewThresholds;
    /** Hatched when the period does not meet the reliability criteria. */
    reliable: boolean;
    /** On the bar itself. */
    class?: string;
    onclick?: (event: MouseEvent) => void;
    children?: Snippet;
  }

  const { percentages, thresholds, reliable, class: className = "", onclick, children }: Props = $props();

  const hatch = $derived(reliable ? null : textureBackground("limited-data"));
  const bands = $derived(rangeBandLines(percentages, thresholds));

  const SWATCH: Record<RangeBandKey, string> = {
    veryHigh: "bg-(--glucose-very-high)",
    high: "bg-(--glucose-high)",
    target: "bg-(--glucose-in-range)",
    low: "bg-(--glucose-low)",
    veryLow: "bg-(--glucose-very-low)",
  };
</script>

<Tooltip.Root>
  <Tooltip.Trigger tabindex={-1}>
    {#snippet child({ props })}
      <div
        {...mergeProps(props, { onclick })}
        class="relative flex min-w-0 cursor-pointer items-center gap-2 @2xl:flex-1"
        data-testid="review-ranges-group"
      >
        {@render children?.()}
        <div
          role="img"
          aria-label={rangesLabel(percentages, reliable)}
          class="relative h-4 min-w-0 {className}"
          data-testid="review-bar"
          data-hatched={hatch ? "" : undefined}
        >
          <WhenNear class="pointer-events-none size-full">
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
      </div>
    {/snippet}
  </Tooltip.Trigger>
  <Tooltip.Content variant="popover" class="text-xs" data-testid="review-bar-tooltip">
    <ul class="space-y-0.5 tabular-nums">
      {#each bands as band (band.key)}
        <li class="flex items-center gap-1.5">
          <span class="size-2.5 shrink-0 rounded-xs {SWATCH[band.key]}" aria-hidden="true"></span>
          {band.text}
        </li>
      {/each}
    </ul>
    {#if !reliable}
      <p class="mt-1 text-muted-foreground">Limited data</p>
    {/if}
  </Tooltip.Content>
</Tooltip.Root>
