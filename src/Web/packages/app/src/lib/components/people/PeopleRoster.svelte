<script lang="ts" module>
  /** The rows a roster mounts at once, and the most each step mounts, within the frame budget of a {@link Reveal}. */
  export const FIRST_ROWS = 10;
  export const ROWS_PER_STEP = 10;
</script>

<script lang="ts">
  import {
    PeopleSortColumn,
    PeopleSortDirection,
    type PeopleSort,
    type TenantOverviewItem,
  } from "@nocturne/api-client";
  import { Button } from "#lib/components/ui/button/index.js";
  import * as DropdownMenu from "#lib/components/ui/dropdown-menu/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import * as Select from "#lib/components/ui/select/index.js";
  import * as Tooltip from "#lib/components/ui/tooltip/index.js";
  import { bgLabel } from "#lib/utils/formatting.js";
  import ArrowDown from "@lucide/svelte/icons/arrow-down";
  import ArrowUp from "@lucide/svelte/icons/arrow-up";
  import ChevronDown from "@lucide/svelte/icons/chevron-down";
  import PersonRow from "./PersonRow.svelte";
  import ReviewRow from "./ReviewRow.svelte";
  import { setPersonSelection } from "./person-selection.js";
  import { Reveal, setReveal } from "./reveal.js";
  import { keepUnchanged, splitFlagged } from "./person.js";
  import { decodeSort, encodeSort, nextSort } from "./people-query.js";
  import { reviewCell, type ReviewCell, type ReviewState } from "./review-lens.js";
  import { hourOfDay, wholePercent } from "./review-format.js";
  import { aboveLabel, belowLabel } from "./review-phrases.svelte.js";
  import { REVIEW_ROW_GRID, ROW_GRID } from "./row-grid.js";

  interface Props {
    /** In the order the API returned them; the roster never reorders. */
    people: TenantOverviewItem[];
    /** The slug of the person whose panel is open. */
    selectedSlug?: string | null;
    onSelect?: (person: TenantOverviewItem) => void;
    hrefFor?: (person: TenantOverviewItem) => string;
    /** Set in the Review lens: the data columns show period statistics in place of the live readings. */
    review?: ReviewState;
    /** The sort the API applied; null for its own order. */
    sort?: PeopleSort | null;
    /** Set when the headings sort the list: called with the sort the viewer chose, or null for the API's own order. */
    onSort?: (sort: PeopleSort | null) => void;
    /** Lists the flagged people under a heading of their own, then the rest: only where the API lists the flagged first. */
    split?: boolean;
    /** Whether the API's own order, with no sort, lists the flagged first; a data or flagged filter orders by name. */
    flaggedFirst?: boolean;
    /** The id of the heading that names the roster, which takes focus when the row to focus is not mounted yet. */
    labelledby?: string;
  }

  const {
    people,
    selectedSlug = null,
    onSelect = () => {},
    hrefFor = () => "#",
    review,
    sort = null,
    onSort,
    split = false,
    flaggedFirst = true,
    labelledby,
  }: Props = $props();

  const ASCENDING = PeopleSortDirection.Ascending;
  const DESCENDING = PeopleSortDirection.Descending;

  /** The sorts the Time in ranges menu offers; a click on the heading itself takes the first. */
  const RANGE_SORTS: PeopleSort[] = [
    { column: PeopleSortColumn.Gri, direction: DESCENDING },
    { column: PeopleSortColumn.TimeInRange, direction: ASCENDING },
    { column: PeopleSortColumn.TimeBelow, direction: DESCENDING },
    { column: PeopleSortColumn.TimeAbove, direction: DESCENDING },
  ];
  const RANGE_COLUMNS = [
    PeopleSortColumn.Gri,
    PeopleSortColumn.TimeInRange,
    PeopleSortColumn.TimeAbove,
    PeopleSortColumn.TimeVeryHigh,
  ];
  const BELOW_COLUMNS = [PeopleSortColumn.TimeBelow, PeopleSortColumn.TimeVeryLow];

  /** The sorts the narrow layout's select offers, after the API's own order. */
  const SORT_CHOICES: Record<"now" | "review", PeopleSort[]> = {
    now: [
      { column: PeopleSortColumn.Name, direction: ASCENDING },
      { column: PeopleSortColumn.Glucose, direction: ASCENDING },
      { column: PeopleSortColumn.Glucose, direction: DESCENDING },
      { column: PeopleSortColumn.ReadingAge, direction: DESCENDING },
      { column: PeopleSortColumn.Alerts, direction: DESCENDING },
      { column: PeopleSortColumn.Reservoir, direction: ASCENDING },
      { column: PeopleSortColumn.PumpBattery, direction: ASCENDING },
    ],
    review: [
      { column: PeopleSortColumn.Name, direction: ASCENDING },
      ...RANGE_SORTS,
      { column: PeopleSortColumn.TimeVeryLow, direction: DESCENDING },
      { column: PeopleSortColumn.TimeVeryHigh, direction: DESCENDING },
      { column: PeopleSortColumn.TimeInRangeChange, direction: ASCENDING },
      { column: PeopleSortColumn.Wear, direction: ASCENDING },
    ],
  };

  const thresholds = $derived(review?.status === "ready" ? review.response.thresholds : undefined);

  function columnName(column: PeopleSortColumn): string {
    switch (column) {
      case PeopleSortColumn.Name:
        return "Name";
      case PeopleSortColumn.Glucose:
        return "Glucose";
      case PeopleSortColumn.ReadingAge:
        return "Reading age";
      case PeopleSortColumn.Alerts:
        return "Alerts";
      case PeopleSortColumn.Reservoir:
        return "Reservoir";
      case PeopleSortColumn.PumpBattery:
        return "Pump battery";
      case PeopleSortColumn.TimeInRange:
        return "Time in range";
      case PeopleSortColumn.TimeInRangeChange:
        return "TIR change";
      case PeopleSortColumn.Gmi:
        return "GMI";
      case PeopleSortColumn.Cv:
        return "CV";
      case PeopleSortColumn.Wear:
        return "Sensor wear";
      case PeopleSortColumn.TimeBelow:
        return thresholds?.low != null ? belowLabel(thresholds.low) : "Below range";
      case PeopleSortColumn.TimeVeryLow:
        return thresholds?.veryLow != null ? belowLabel(thresholds.veryLow) : "Very low";
      case PeopleSortColumn.TimeAbove:
        return thresholds?.high != null ? aboveLabel(thresholds.high) : "Above range";
      case PeopleSortColumn.TimeVeryHigh:
        return thresholds?.veryHigh != null ? aboveLabel(thresholds.veryHigh) : "Very high";
      case PeopleSortColumn.Gri:
        return "Glycemia Risk Index";
    }
  }

  function sortLabel(choice: PeopleSort | null): string {
    if (!choice) return flaggedFirst ? "Flagged first, then by name" : "By name";
    const name = columnName(choice.column);
    if (choice.column === PeopleSortColumn.Name) {
      return choice.direction === ASCENDING ? "Name, A to Z" : "Name, Z to A";
    }
    return choice.direction === ASCENDING ? `${name}, lowest first` : `${name}, highest first`;
  }

  const lens = $derived(review ? "review" : "now");
  const choices = $derived.by(() => {
    const listed = SORT_CHOICES[lens];
    const shown = sort && !listed.some((choice) => encodeSort(choice) === encodeSort(sort)) ? [sort] : [];
    return [null, ...shown, ...listed];
  });

  function ariaSort(columns: PeopleSortColumn[]) {
    if (!onSort || !sort || !columns.includes(sort.column)) return undefined;
    return sort.direction === DESCENDING ? "descending" : "ascending";
  }

  function sortBy(column: PeopleSortColumn, first: PeopleSortDirection = ASCENDING) {
    onSort?.(nextSort(sort, column, first));
  }

  let root = $state<HTMLElement>();

  setPersonSelection({
    get selectedSlug() {
      return selectedSlug;
    },
    hrefFor: (person) => hrefFor(person),
    select: (person) => onSelect(person),
  });

  /** Focuses the person's row, or the roster while the reveal has not reached that row yet. */
  export function focusRow(slug: string) {
    (root?.querySelector<HTMLElement>(`[data-person="${CSS.escape(slug)}"]`) ?? root)?.focus();
  }

  const { flagged, others } = $derived(split ? splitFlagged(people) : { flagged: [], others: people });

  const reveal = new Reveal();
  setReveal(reveal);
  $effect(() => () => reveal.destroy());

  // Each lens has its own rows, so a switch mounts them afresh, a step at a time.
  let revealed = $state<{ lens: string; rows: number } | null>(null);
  let mounted = new Set<string | undefined>();
  /**
   * How many rows are mounted, in section order. An answer whose people are not on screen yet (a search cleared or
   * changed, a filter swapped) keeps the rows up to the step's worth of new ones and leaves the rest to the steps,
   * whatever the count was before.
   */
  const shownRows = $derived.by(() => {
    const ordered = [...flagged, ...others];
    const asked = revealed?.lens === lens ? revealed.rows : FIRST_ROWS;
    let rows = 0;
    let fresh = 0;
    for (const person of ordered.slice(0, asked)) {
      if (!mounted.has(person.tenantId) && ++fresh > ROWS_PER_STEP) break;
      rows++;
    }
    rows = Math.max(rows, Math.min(asked, FIRST_ROWS));
    mounted = new Set(ordered.slice(0, rows).map((person) => person.tenantId));
    return rows;
  });
  // The step reads the count when it runs, so a poll or an answer that lands while it waits cannot move it backwards.
  $effect(() => {
    if (shownRows < people.length)
      reveal.scheduleSized(ROWS_PER_STEP, (count) => (revealed = { lens, rows: shownRows + count }));
  });
  const reviewByTenant = $derived(
    Object.fromEntries(
      (review?.status === "ready" ? (review.response.people ?? []) : []).flatMap(
        (entry) => (entry.tenantId ? [[entry.tenantId, entry] as const] : [])
      )
    )
  );

  let heldCells: { tenantId?: string; cell: ReviewCell }[] = [];
  /** Each person's review cells, the same object while what they show is the same, so a new answer renders only the rows it changed. */
  const cells = $derived.by(() => {
    const next = review
      ? people.map((person) => ({
          tenantId: person.tenantId,
          cell: reviewCell(review, person.tenantId ? reviewByTenant[person.tenantId] : undefined),
        }))
      : [];
    heldCells = keepUnchanged(heldCells, next);
    return new Map(heldCells.map((entry) => [entry.tenantId, entry.cell]));
  });

  function cellOf(person: TenantOverviewItem): ReviewCell {
    return cells.get(person.tenantId) ?? { kind: "loading" };
  }

  /** Every column of the widest layout, which a section's heading row spans. */
  const columnCount = $derived(review ? 8 : 7);

  type Line =
    | { key: string; kind: "title"; title: string; count: number }
    | { key: string; kind: "person"; person: TenantOverviewItem };

  /** The same line for the same person object, so an answer that keeps a person renders nothing of their row again. */
  const personLines = new WeakMap<TenantOverviewItem, Line>();
  function personLine(person: TenantOverviewItem): Line {
    let line = personLines.get(person);
    if (!line) {
      line = { key: person.tenantId ?? person.slug ?? "", kind: "person", person };
      personLines.set(person, line);
    }
    return line;
  }

  /**
   * The mounted rows, each section's title row before its people. One keyed list, so a sort that ends the split moves
   * the rows it has and mounts none again.
   */
  const lines = $derived.by(() => {
    const result: Line[] = [];
    const add = (title: string | null, all: TenantOverviewItem[], shown: number) => {
      if (title) result.push({ key: `title:${title}`, kind: "title", title, count: all.length });
      for (const person of all.slice(0, shown)) result.push(personLine(person));
    };
    if (flagged.length > 0) {
      add("Flagged", flagged, shownRows);
      if (others.length > 0) add("Other people", others, Math.max(0, shownRows - flagged.length));
    } else {
      add(null, others, shownRows);
    }
    return result;
  });

  const PROFILE_TICKS = [0, 6, 12, 18];
</script>

{#snippet arrow(active: boolean)}
  {#if active && sort?.direction === DESCENDING}
    <ArrowDown aria-hidden="true" />
  {:else if active}
    <ArrowUp aria-hidden="true" />
  {/if}
{/snippet}

{#snippet heading(
  label: string,
  column: PeopleSortColumn,
  options: {
    align?: string;
    first?: PeopleSortDirection;
    name?: string;
    columns?: PeopleSortColumn[];
    sub?: string;
    /** For a label wider than its column: it takes two lines, as a heading with a `sub` does. */
    wrap?: boolean;
  } = {}
)}
  {@const columns = options.columns ?? [column]}
  <div role="columnheader" class="flex min-w-0 items-center {options.align ?? ''}" aria-sort={ariaSort(columns)}>
    {#if onSort}
      <Button
        variant="subtle"
        size="inline-xs"
        class={options.wrap ? "shrink text-right whitespace-normal" : undefined}
        aria-label={options.name}
        onclick={() => sortBy(column, options.first)}
      >
        <span class="flex flex-col {options.sub ? 'items-end' : ''} {options.wrap ? 'leading-tight' : ''}">
          <span class="inline-flex items-center gap-1">
            {label}
            {@render arrow(!!sort && columns.includes(sort.column))}
          </span>
          {#if options.sub}
            <span class="text-2xs">{options.sub}</span>
          {/if}
        </span>
      </Button>
    {:else}
      <span
        class="flex flex-col {options.sub ? 'items-end' : ''} {options.wrap ? 'text-right leading-tight' : ''}"
        aria-label={options.name}
      >
        <span>{label}</span>
        {#if options.sub}<span class="text-2xs">{options.sub}</span>{/if}
      </span>
    {/if}
  </div>
{/snippet}

{#snippet rangesHeading()}
  {@const active = !!sort && RANGE_COLUMNS.includes(sort.column)}
  <div role="columnheader" class="flex items-center gap-0.5" aria-sort={ariaSort(RANGE_COLUMNS)}>
    {#if onSort}
      <Button
        variant="subtle"
        size="inline-xs"
        aria-label="Time in ranges, sort by Glycemia Risk Index"
        title="Sort by Glycemia Risk Index"
        onclick={() => sortBy(PeopleSortColumn.Gri, DESCENDING)}
      >
        Time in ranges
        {@render arrow(active)}
      </Button>
      <DropdownMenu.Root>
        <DropdownMenu.Trigger>
          {#snippet child({ props }: { props: Record<string, unknown> })}
            <Button
              {...props}
              variant="subtle"
              size="inline-xs"
              aria-label="More sorts for time in ranges"
              data-testid="ranges-sort"
            >
              <ChevronDown aria-hidden="true" />
            </Button>
          {/snippet}
        </DropdownMenu.Trigger>
        <DropdownMenu.Content align="start" class="w-64">
          <DropdownMenu.Label>Sort by</DropdownMenu.Label>
          <DropdownMenu.RadioGroup
            bind:value={
              () => encodeSort(sort),
              (value: string) => onSort(decodeSort(value) ?? null)
            }
          >
            {#each RANGE_SORTS as choice (encodeSort(choice))}
              <DropdownMenu.RadioItem value={encodeSort(choice)}>{sortLabel(choice)}</DropdownMenu.RadioItem>
            {/each}
          </DropdownMenu.RadioGroup>
          {#if active}
            <DropdownMenu.Separator />
            <DropdownMenu.Item onSelect={() => onSort(null)}>Remove the sort</DropdownMenu.Item>
          {/if}
        </DropdownMenu.Content>
      </DropdownMenu.Root>
    {:else}
      <span>Time in ranges</span>
    {/if}
  </div>
{/snippet}

{#snippet headings()}
  <div role="rowgroup" class="hidden @2xl:block">
    <div
      role="row"
      class="{review ? REVIEW_ROW_GRID : ROW_GRID} border-b text-xs text-muted-foreground"
      data-testid="people-column-labels"
    >
      {#if review}
        {@render heading("Person", PeopleSortColumn.Name)}
        {@render rangesHeading()}
        {@render heading(
          thresholds?.low != null ? belowLabel(thresholds.low) : "Below range",
          PeopleSortColumn.TimeBelow,
          {
            align: "justify-end",
            first: DESCENDING,
            columns: BELOW_COLUMNS,
            sub: thresholds?.veryLow != null ? belowLabel(thresholds.veryLow) : "Very low",
          }
        )}
        {@render heading("TIR change", PeopleSortColumn.TimeInRangeChange, {
          align: "justify-end",
          name: "TIR change: the change in time in range from the previous period, in points",
        })}
        <div role="columnheader" class="hidden flex-col @4xl:flex">
          <span>Glucose by hour</span>
          <span class="grid grid-cols-4 text-2xs" aria-hidden="true">
            {#each PROFILE_TICKS as hour (hour)}<span>{hourOfDay(hour)}</span>{/each}
          </span>
        </div>
        {@render heading("GMI", PeopleSortColumn.Gmi, {
          align: "justify-end",
          name: "GMI, glucose management indicator",
        })}
        {@render heading("CV", PeopleSortColumn.Cv, {
          align: "justify-end",
          name: "CV, coefficient of variation",
        })}
        {@render heading("Sensor wear", PeopleSortColumn.Wear, {
          align: "justify-end",
          wrap: true,
          name:
            thresholds?.sufficientWear != null
              ? `Sensor wear, limited data under ${wholePercent(thresholds.sufficientWear)}`
              : undefined,
        })}
      {:else}
        {@render heading("Person", PeopleSortColumn.Name)}
        {@render heading(`Glucose, ${bgLabel()}`, PeopleSortColumn.Glucose)}
        {@render heading("Reading age", PeopleSortColumn.ReadingAge)}
        <div role="columnheader" class="hidden @4xl:block">Last 3 hours</div>
        {@render heading("Alerts", PeopleSortColumn.Alerts, { align: "justify-end" })}
        {@render heading("Reservoir", PeopleSortColumn.Reservoir)}
        {@render heading("Pump battery", PeopleSortColumn.PumpBattery)}
      {/if}
    </div>
  </div>
{/snippet}

<div
  class="@container space-y-3 outline-none"
  role="region"
  aria-labelledby={labelledby}
  tabindex="-1"
  bind:this={root}
>
  {#if onSort}
    <div class="flex items-center gap-2 @2xl:hidden">
      <Label for="people-sort" class="shrink-0">Sort</Label>
      <Select.Root
        type="single"
        value={encodeSort(sort)}
        onValueChange={(value) => onSort(decodeSort(value) ?? null)}
      >
        <Select.Trigger id="people-sort" class="w-full max-w-80" data-testid="people-sort">
          {sortLabel(sort)}
        </Select.Trigger>
        <Select.Content>
          {#each choices as choice (encodeSort(choice))}
            <Select.Item value={encodeSort(choice)} label={sortLabel(choice)} />
          {/each}
        </Select.Content>
      </Select.Root>
    </div>
  {/if}
  <div role="table" aria-labelledby={labelledby} data-testid="people-table">
    {@render headings()}
    <div role="rowgroup">
      <Tooltip.Provider delayDuration={150}>
        {#each lines as line (line.key)}
          {#if line.kind === "title"}
            <div role="row">
              <div role="cell" aria-colspan={columnCount} class="px-3 pt-5 pb-1">
                <h2 class="text-sm font-semibold">
                  {line.title}
                  <span class="font-normal text-muted-foreground tabular-nums">{line.count}</span>
                </h2>
              </div>
            </div>
          {:else if review}
            <ReviewRow person={line.person} cell={cellOf(line.person)} />
          {:else}
            <PersonRow person={line.person} />
          {/if}
        {/each}
      </Tooltip.Provider>
    </div>
  </div>
</div>
