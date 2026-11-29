<script lang="ts">
  import type { TenantOverviewItem } from "@nocturne/api-client";
  import FlagMark from "./FlagMark.svelte";
  import LimitedData from "./LimitedData.svelte";
  import NoFigure from "./NoFigure.svelte";
  import PersonCell from "./PersonCell.svelte";
  import PersonSelect from "./PersonSelect.svelte";
  import ReviewBar from "./ReviewBar.svelte";
  import ReviewChange from "./ReviewChange.svelte";
  import ReviewNotice from "./ReviewNotice.svelte";
  import ReviewProfile from "./ReviewProfile.svelte";
  import { onePlacePercent, wholePercent } from "./review-format.js";
  import { cellFlags } from "./review-flags.js";
  import { isNotReliable, type ReviewCell } from "./review-lens.js";
  import { belowLabel } from "./review-phrases.svelte.js";
  import { REVIEW_ROW_GRID, ROW_ITEM } from "./row-grid.js";

  interface Props {
    person: TenantOverviewItem;
    cell: ReviewCell;
  }

  const { person, cell }: Props = $props();

  /** Every column of the review, for a notice that spans the figures. */
  const FIGURE_COLUMNS = 7;

  const flags = $derived(cell.kind === "figures" ? cellFlags(person, cell.days) : {});
</script>

{#snippet figure(value: number | undefined | null, digits: "whole" | "one")}
  {#if value != null}
    {digits === "one" ? onePlacePercent(value) : wholePercent(value)}
  {:else}
    <NoFigure />
  {/if}
{/snippet}

<div
  role="row"
  class="{ROW_ITEM} flex flex-wrap items-center gap-x-3 gap-y-1 {REVIEW_ROW_GRID}"
  data-testid="review-row"
  data-row={person.slug}
>
  <div role="rowheader" class="min-w-0 basis-full @2xl:basis-auto">
    <PersonSelect {person}>
      <PersonCell {person} class="relative" />
    </PersonSelect>
  </div>
  {#if cell.kind === "figures"}
    {@const statistics = cell.statistics}
    {@const thresholds = cell.thresholds}
    {@const timeInRange = statistics.timeInRange}
    {@const notReliable = isNotReliable(statistics)}
    {@const lowWear = statistics.lowWear === true}
    <div role="cell" class="flex min-w-0 items-center gap-2" data-testid="review-ranges">
      {#if timeInRange?.target != null}
        <FlagMark flags={flags.ranges}>
          <span class="text-sm tabular-nums @2xl:w-9 @2xl:text-right" aria-hidden="true">
            {wholePercent(timeInRange.target)}
          </span>
        </FlagMark>
        <span class="text-xs text-muted-foreground @2xl:hidden" aria-hidden="true">in range</span>
        <ReviewBar
          percentages={timeInRange}
          reliable={!notReliable}
          class="pointer-events-none w-16 @2xl:w-auto @2xl:flex-1"
        />
      {:else}
        <span class="text-sm text-muted-foreground"><NoFigure /></span>
      {/if}
      {#if notReliable}
        <LimitedData iconOnly />
      {/if}
    </div>
    <div
      role="cell"
      class="flex items-baseline gap-x-2 text-sm tabular-nums @2xl:flex-col @2xl:items-end"
      data-testid="review-below"
    >
      {#if statistics.timeBelowRange != null}
        <span class="inline-flex items-baseline gap-1">
          <FlagMark flags={flags.below}>{onePlacePercent(statistics.timeBelowRange)}</FlagMark>
          {#if thresholds.low != null}
            <span class="text-xs text-muted-foreground @2xl:hidden">{belowLabel(thresholds.low, true)}</span>
          {/if}
        </span>
        {#if statistics.timeVeryLow != null}
          <span class="inline-flex items-baseline gap-1 text-xs text-muted-foreground">
            <FlagMark flags={flags.veryLow}>{onePlacePercent(statistics.timeVeryLow)}</FlagMark>
            {#if thresholds.veryLow != null}
              <span class="@2xl:sr-only">{belowLabel(thresholds.veryLow, true)}</span>
            {/if}
          </span>
        {/if}
      {:else}
        <NoFigure />
      {/if}
    </div>
    <div role="cell" class="@2xl:text-right">
      <ReviewChange change={statistics.timeInRangeChange} days={cell.days} />
    </div>
    <div role="cell" class="hidden @4xl:block">
      {#if statistics.hourlyProfile}
        <ReviewProfile
          profile={statistics.hourlyProfile}
          {thresholds}
          limited={lowWear}
          class="pointer-events-none h-8 w-full"
        />
      {/if}
    </div>
    <div role="cell" class="hidden text-right text-sm tabular-nums @2xl:block" data-testid="review-gmi">
      <FlagMark flags={flags.gmi}>{@render figure(statistics.gmi, "one")}</FlagMark>
    </div>
    <div role="cell" class="hidden text-right text-sm tabular-nums @2xl:block" data-testid="review-cv">
      <FlagMark flags={flags.cv}>{@render figure(statistics.coefficientOfVariation, "whole")}</FlagMark>
    </div>
    <div
      role="cell"
      class="ml-auto flex items-center justify-end gap-1 text-sm tabular-nums @2xl:ml-0"
      data-testid="review-wear"
    >
      {#if lowWear || flags.wear}
        <span class="text-xs text-muted-foreground @2xl:sr-only">Wear</span>
        <FlagMark flags={flags.wear}>{@render figure(statistics.cgmActivePercent, "whole")}</FlagMark>
      {/if}
    </div>
  {:else}
    <div role="cell" aria-colspan={FIGURE_COLUMNS} class="@2xl:col-[2/-1]">
      {#if cell.kind !== "read-failed"}
        <ReviewNotice {cell} />
      {/if}
    </div>
  {/if}
</div>
