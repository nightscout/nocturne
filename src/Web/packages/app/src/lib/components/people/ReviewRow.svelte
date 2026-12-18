<script lang="ts">
  import { PeopleColumn, type TenantOverviewItem } from "@nocturne/api-client";
  import { formatGmi } from "#lib/utils/a1c-formatting.js";
  import { formatNumber } from "#lib/utils/formatting.js";
  import LimitedData from "./LimitedData.svelte";
  import NoFigure from "./NoFigure.svelte";
  import PersonCell from "./PersonCell.svelte";
  import ReviewBar from "./ReviewBar.svelte";
  import GoalsCount from "./GoalsCount.svelte";
  import ReviewChange from "./ReviewChange.svelte";
  import ReviewNotice from "./ReviewNotice.svelte";
  import ReviewProfile from "./ReviewProfile.svelte";
  import { onePlacePercent, wholePercent } from "#lib/utils/formatting.js";
  import { isNotReliable, type ReviewCell } from "./review-lens.js";
  import { aboveLabel, belowLabel } from "./review-phrases.svelte.js";
  import { ROW_GRID, ROW_ITEM } from "./row-grid.js";
  import { targetGroupLabel, targetGroupShortLabel } from "#lib/utils/target-group-text.svelte.js";

  interface Props {
    person: TenantOverviewItem;
    cell: ReviewCell;
    /** The columns after the person, in the table's order. */
    columns: readonly PeopleColumn[];
  }

  const { person, cell, columns }: Props = $props();

  /**
   * The limited data mark has no column of its own: time in ranges carries it for the period,
   * sensor wear for low wear.
   */
  const limitedUnmarked = $derived(
    cell.kind === "figures" &&
      ((isNotReliable(cell.statistics) && !columns.includes(PeopleColumn.TimeInRanges)) ||
        (cell.statistics.lowWear === true && !columns.includes(PeopleColumn.Wear)))
  );

  let row = $state<HTMLElement>();
  /** The person's link has keyboard focus: the time in ranges tooltip shows for it (ReviewBar). */
  let linkFocused = $state(false);

  const LINK = "a[data-person]";

  /**
   * A click on the time in ranges goes to the person's link, which is under it, so the link decides
   * as it does for the rest of the row: a plain click opens the panel, a modified or a middle click
   * a new tab.
   */
  function toLink(event: MouseEvent) {
    row?.querySelector(LINK)?.dispatchEvent(new MouseEvent(event.type, event));
  }

  /**
   * Below the grid the goals cell is a line of its own, which a read that carries no goals does not
   * get.
   */
  const hasGoals = $derived(person.goals != null);

  /**
   * Where the goals column is among the columns shown; -1 where it is not shown. The goals are
   * judged over their own days on a read of their own, so a notice in place of the period's figures
   * leaves the goals cell in its column: the notice spans the columns before it, or those after it
   * where it is the first, and an empty cell spans the rest.
   */
  const goalsAt = $derived(columns.indexOf(PeopleColumn.Goals));
  const goalsFirst = $derived(goalsAt === 0);
  const noticeSpan = $derived(
    goalsAt < 0 ? columns.length : goalsFirst ? columns.length - 1 : goalsAt
  );
  const noticeLines = $derived(
    goalsAt < 0 || goalsFirst ? `${goalsFirst ? 3 : 2} / -1` : `2 / ${2 + goalsAt}`
  );
  const afterGoals = $derived(goalsAt > 0 ? columns.length - goalsAt - 1 : 0);
</script>

{#snippet goalsCell()}
  <div
    role="cell"
    class="order-last basis-full items-center gap-1 @2xl:order-none @2xl:basis-auto
      {hasGoals ? 'flex' : 'hidden @2xl:flex'}"
    data-testid="review-goals"
  >
    <span class="text-xs text-muted-foreground @2xl:sr-only">Goals</span>
    <GoalsCount goals={person.goals} besidePeriod />
  </div>
{/snippet}

{#snippet figure(value: number | undefined | null)}
  {#if value != null}
    {wholePercent(value)}
  {:else}
    <NoFigure />
  {/if}
{/snippet}

<!-- A band's share of the period over the share of the band inside it, each named by its edge where no heading does. -->
{#snippet band(
  value: number | undefined | null,
  inner: number | undefined | null,
  label: string | null,
  innerLabel: string | null,
  testid: string
)}
  <div
    role="cell"
    class="flex items-baseline gap-x-2 text-sm tabular-nums @2xl:flex-col @2xl:items-end"
    data-testid={testid}
  >
    {#if value != null}
      <span class="inline-flex items-baseline gap-1">
        {onePlacePercent(value)}
        {#if label}
          <span class="text-xs text-muted-foreground @2xl:hidden">{label}</span>
        {/if}
      </span>
      {#if inner != null}
        <span class="inline-flex items-baseline gap-1 text-xs text-muted-foreground">
          {onePlacePercent(inner)}
          {#if innerLabel}
            <span class="@2xl:sr-only">{innerLabel}</span>
          {/if}
        </span>
      {/if}
    {:else}
      <NoFigure />
    {/if}
  </div>
{/snippet}

<div
  role="row"
  class="{ROW_ITEM} flex flex-wrap items-center gap-x-3 gap-y-1 {ROW_GRID}"
  data-testid="review-row"
  data-row={person.slug}
  bind:this={row}
  onfocusin={(event) =>
    (linkFocused =
      event.target instanceof Element && event.target.matches(`${LINK}:focus-visible`))}
  onfocusout={() => (linkFocused = false)}
>
  <div role="rowheader" class="min-w-0 basis-full @2xl:basis-auto">
    <PersonCell {person} alerts limitedData={limitedUnmarked} />
    {#if cell.kind === "figures" && cell.statistics.targetGroup != null}
      <span
        class="block truncate text-xs text-muted-foreground"
        data-testid="review-target-group"
        title={targetGroupLabel(cell.statistics.targetGroup)}
      >
        {targetGroupShortLabel(cell.statistics.targetGroup)}
      </span>
    {/if}
  </div>
  {#if cell.kind === "figures"}
    {@const statistics = cell.statistics}
    {@const thresholds = cell.thresholds}
    {@const timeInRange = statistics.timeInRange}
    {@const notReliable = isNotReliable(statistics)}
    {@const lowWear = statistics.lowWear === true}
    {#each columns as column (column)}
      {#if column === PeopleColumn.TimeInRanges}
        <div role="cell" class="flex min-w-0 items-center gap-2" data-testid="review-ranges">
          {#if timeInRange?.target != null}
            <ReviewBar
              percentages={timeInRange}
              {thresholds}
              reliable={!notReliable}
              class="w-16 @2xl:w-auto @2xl:flex-1"
              onclick={toLink}
              onauxclick={toLink}
              bind:linkFocused
            >
              <span class="text-sm tabular-nums @2xl:w-9 @2xl:text-right" aria-hidden="true">
                {wholePercent(timeInRange.target)}
              </span>
              <span class="text-xs text-muted-foreground @2xl:hidden" aria-hidden="true"
                >in range</span
              >
            </ReviewBar>
          {:else}
            <span class="text-sm text-muted-foreground"><NoFigure /></span>
          {/if}
          {#if notReliable}
            <LimitedData iconOnly />
          {:else}
            <!-- The mark's place, kept in every row on the grid so that each bar has the same width. -->
            <span class="hidden w-3.5 shrink-0 @2xl:block"></span>
          {/if}
        </div>
      {:else if column === PeopleColumn.TimeBelow}
        {@render band(
          statistics.timeBelowRange,
          statistics.timeVeryLow,
          thresholds.low != null ? belowLabel(thresholds.low, true) : null,
          thresholds.veryLow != null ? belowLabel(thresholds.veryLow, true) : null,
          "review-below"
        )}
      {:else if column === PeopleColumn.TimeAbove}
        {@render band(
          statistics.timeAboveRange,
          statistics.timeVeryHigh,
          thresholds.high != null ? aboveLabel(thresholds.high, true) : null,
          thresholds.veryHigh != null ? aboveLabel(thresholds.veryHigh, true) : null,
          "review-above"
        )}
      {:else if column === PeopleColumn.TimeInRangeChange}
        <!-- Half the line below the grid, so the change starts the last line of every row, with the wear at its end. -->
        <div role="cell" class="basis-1/2 @2xl:text-right">
          <ReviewChange change={statistics.timeInRangeChange} days={cell.days} />
        </div>
      {:else if column === PeopleColumn.Goals}
        {@render goalsCell()}
      {:else if column === PeopleColumn.HourlyProfile}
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
      {:else if column === PeopleColumn.Gmi}
        <div
          role="cell"
          class="hidden text-right text-sm tabular-nums @2xl:block"
          data-testid="review-gmi"
        >
          {#if statistics.gmi != null}
            {formatGmi(statistics.gmi)}
          {:else}
            <NoFigure />
          {/if}
        </div>
      {:else if column === PeopleColumn.Cv}
        <div
          role="cell"
          class="hidden text-right text-sm tabular-nums @2xl:block"
          data-testid="review-cv"
        >
          {@render figure(statistics.coefficientOfVariation)}
        </div>
      {:else if column === PeopleColumn.Gri}
        <div
          role="cell"
          class="hidden text-right text-sm tabular-nums @2xl:block"
          data-testid="review-gri"
        >
          {#if statistics.gri != null}
            {formatNumber(Math.round(statistics.gri))}
          {:else}
            <NoFigure />
          {/if}
        </div>
      {:else if column === PeopleColumn.Wear}
        <div
          role="cell"
          class="ml-auto flex items-center justify-end gap-1 text-sm tabular-nums @2xl:ml-0 {lowWear
            ? 'font-medium'
            : 'text-muted-foreground'}"
          data-testid="review-wear"
        >
          <span class="text-xs font-normal text-muted-foreground @2xl:sr-only">Sensor wear</span>
          {#if lowWear}
            <LimitedData iconOnly />
          {/if}
          {@render figure(statistics.cgmActivePercent)}
        </div>
      {/if}
    {/each}
  {:else}
    {#if goalsFirst}
      {@render goalsCell()}
    {/if}
    {#if noticeSpan > 0}
      <div
        role="cell"
        aria-colspan={noticeSpan}
        class="@2xl:col-(--notice-lines)"
        style:--notice-lines={noticeLines}
      >
        {#if cell.kind !== "read-failed"}
          <ReviewNotice {cell} />
        {/if}
      </div>
    {/if}
    {#if goalsAt > 0}
      {@render goalsCell()}
    {/if}
    {#if afterGoals > 0}
      <div
        role="cell"
        aria-colspan={afterGoals}
        class="hidden @2xl:col-(--after-goals) @2xl:block"
        style:--after-goals="{3 + goalsAt} / -1"
      ></div>
    {/if}
  {/if}
</div>
