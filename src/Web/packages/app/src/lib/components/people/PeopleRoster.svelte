<script lang="ts" module>
  /**
   * The rows a roster mounts at once, and the most each step mounts, within the frame budget of a
   * {@link Reveal}.
   */
  export const FIRST_ROWS = 10;
  export const ROWS_PER_STEP = 10;
</script>

<script lang="ts">
  import {
    PeopleColumn,
    PeopleSortColumn,
    PeopleSortDirection,
    type PeopleSort,
    type TenantOverviewItem,
  } from "@nocturne/api-client";
  import { Button } from "#lib/components/ui/button/index.js";
  import * as DropdownMenu from "#lib/components/ui/dropdown-menu/index.js";
  import * as Tooltip from "#lib/components/ui/tooltip/index.js";
  import { bgLabel, wholePercent } from "#lib/utils/formatting.js";
  import ArrowDown from "@lucide/svelte/icons/arrow-down";
  import ArrowUp from "@lucide/svelte/icons/arrow-up";
  import ChevronDown from "@lucide/svelte/icons/chevron-down";
  import PersonRow from "./PersonRow.svelte";
  import ReviewRow from "./ReviewRow.svelte";
  import { ownDaysNote } from "./person-goals.svelte.js";
  import { setPersonSelection } from "./person-selection.js";
  import { Reveal, setReveal } from "./reveal.js";
  import { keepUnchanged, splitFlagged } from "./person.js";
  import {
    DEFAULT_COLUMNS,
    NAME_SORT,
    columnSort,
    rowGrid,
    type ColumnSort,
  } from "./people-columns.js";
  import { decodeSort, encodeSort, nextSort } from "./people-query.js";
  import { RANGE_SORTS, sortLabel } from "./people-sort-text.svelte.js";
  import { reviewCell, type ReviewCell, type ReviewState } from "./review-lens.js";
  import { hourOfDay } from "./review-format.js";
  import { aboveLabel, belowLabel } from "./review-phrases.svelte.js";
  import { ROW_GRID } from "./row-grid.js";

  interface Props {
    /** In the order the API returned them; the roster never reorders. */
    people: TenantOverviewItem[];
    /** The slug of the person whose panel is open. */
    selectedSlug?: string | null;
    onSelect?: (person: TenantOverviewItem) => void;
    hrefFor?: (person: TenantOverviewItem) => string;
    /**
     * Set in the Review lens: the data columns show period statistics in place of the live
     * readings.
     */
    review?: ReviewState;
    /**
     * The columns after the person, of the lens shown, in the table's order; the lens's own when
     * left out.
     */
    columns?: readonly PeopleColumn[];
    /** The sort the API applied; null for its own order. */
    sort?: PeopleSort | null;
    /**
     * Set when the headings sort the list: called with the sort the viewer chose, or null for the
     * API's own order.
     */
    onSort?: (sort: PeopleSort | null) => void;
    /**
     * Lists the flagged people under a heading of their own, then the rest: only where the API
     * lists the flagged first.
     */
    split?: boolean;
    /**
     * The id of the heading that names the roster, which takes focus when the row to focus is not
     * mounted yet.
     */
    labelledby?: string;
  }

  const {
    people,
    selectedSlug = null,
    onSelect = () => {},
    hrefFor = () => "#",
    review,
    columns: chosenColumns,
    sort = null,
    onSort,
    split = false,
    labelledby,
  }: Props = $props();

  const DESCENDING = PeopleSortDirection.Descending;

  const thresholds = $derived(review?.status === "ready" ? review.response.thresholds : undefined);
  const sufficientWear = $derived(
    review?.status === "ready" ? review.response.sufficientWear : undefined
  );

  const lens = $derived(review ? "review" : "now");
  const columns = $derived(chosenColumns ?? DEFAULT_COLUMNS[lens]);
  const grid = $derived(rowGrid(columns, false));
  const wideGrid = $derived(rowGrid(columns, true));

  function ariaSort(owns: readonly PeopleSortColumn[]) {
    if (!onSort || !sort || !owns.includes(sort.column)) return undefined;
    return sort.direction === DESCENDING ? "descending" : "ascending";
  }

  function sortBy({ column, first }: ColumnSort) {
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

  const { flagged, others } = $derived(
    split ? splitFlagged(people) : { flagged: [], others: people }
  );

  const reveal = new Reveal();
  setReveal(reveal);
  $effect(() => () => reveal.destroy());

  // Each lens has its own rows, so a switch mounts them afresh, a step at a time.
  let revealed = $state<{ lens: string; rows: number } | null>(null);
  let mounted = new Set<string | undefined>();
  /**
   * How many rows are mounted, in section order. An answer whose people are not on screen yet (a
   * search cleared or changed, a filter swapped) keeps the rows up to the step's worth of new ones
   * and leaves the rest to the steps, whatever the count was before.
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
      reveal.scheduleSized(
        ROWS_PER_STEP,
        (count) => (revealed = { lens, rows: shownRows + count })
      );
  });
  const reviewByTenant = $derived(
    Object.fromEntries(
      (review?.status === "ready" ? (review.response.people ?? []) : []).flatMap((entry) =>
        entry.tenantId ? [[entry.tenantId, entry] as const] : []
      )
    )
  );

  let heldCells: { tenantId?: string; cell: ReviewCell }[] = [];
  /**
   * Each person's review cells, the same object while what they show is the same, so a new answer
   * renders only the rows it changed.
   */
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
  const columnCount = $derived(columns.length + 1);

  type Line =
    | { key: string; kind: "title"; title: string; count: number }
    | { key: string; kind: "person"; person: TenantOverviewItem };

  /**
   * The same line for the same person object, so an answer that keeps a person renders nothing of
   * their row again.
   */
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
   * The mounted rows, each section's title row before its people. One keyed list, so a sort that
   * ends the split moves the rows it has and mounts none again.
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
  columnSort: ColumnSort | undefined,
  options: {
    align?: string;
    name?: string;
    sub?: string;
    title?: string;
    /** For a label wider than its column: it takes two lines, as a heading with a `sub` does. */
    wrap?: boolean;
  } = {}
)}
  {@const owns = columnSort?.owns ?? []}
  <div
    role="columnheader"
    class="flex min-w-0 items-center {options.align ?? ''}"
    aria-sort={ariaSort(owns)}
    title={options.title}
  >
    {#if onSort && columnSort}
      <Button
        variant="subtle"
        size="inline-xs"
        class={options.wrap ? "shrink text-right whitespace-normal" : undefined}
        aria-label={options.name}
        onclick={() => sortBy(columnSort)}
      >
        <span
          class="flex flex-col {options.sub ? 'items-end' : ''} {options.wrap
            ? 'leading-tight'
            : ''}"
        >
          <span class="inline-flex items-center gap-1">
            {label}
            {@render arrow(!!sort && owns.includes(sort.column))}
          </span>
          {#if options.sub}
            <span class="text-2xs">{options.sub}</span>
          {/if}
        </span>
      </Button>
    {:else}
      <span
        class="flex flex-col {options.sub ? 'items-end' : ''} {options.wrap
          ? 'text-right leading-tight'
          : ''}"
        aria-label={options.name}
      >
        <span>{label}</span>
        {#if options.sub}<span class="text-2xs">{options.sub}</span>{/if}
      </span>
    {/if}
  </div>
{/snippet}

{#snippet rangesHeading(columnSort: ColumnSort)}
  {@const active = !!sort && columnSort.owns.includes(sort.column)}
  <div role="columnheader" class="flex items-center gap-0.5" aria-sort={ariaSort(columnSort.owns)}>
    {#if onSort}
      <Button
        variant="subtle"
        size="inline-xs"
        aria-label="Time in ranges, sort by Glycemia Risk Index"
        title="Sort by Glycemia Risk Index"
        onclick={() => sortBy(columnSort)}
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
              () => encodeSort(sort), (value: string) => onSort(decodeSort(value) ?? null)
            }
          >
            {#each RANGE_SORTS as choice (encodeSort(choice))}
              <DropdownMenu.RadioItem value={encodeSort(choice)}>
                {sortLabel(choice, thresholds)}
              </DropdownMenu.RadioItem>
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
      class="{ROW_GRID} border-b text-xs text-muted-foreground"
      data-testid="people-column-labels"
    >
      {@render heading("Person", NAME_SORT)}
      {#each columns as column (column)}
        {@const sorts = columnSort(column, columns)}
        {#if column === PeopleColumn.Glucose}
          {@render heading(`Glucose, ${bgLabel()}`, sorts)}
        {:else if column === PeopleColumn.ReadingAge}
          {@render heading("Reading age", sorts)}
        {:else if column === PeopleColumn.RecentGlucose}
          <div role="columnheader" class="hidden @4xl:block">Last 3 hours</div>
        {:else if column === PeopleColumn.Alerts}
          {@render heading("Alerts", sorts, { align: "justify-end" })}
        {:else if column === PeopleColumn.Iob}
          {@render heading("IOB", sorts, { name: "IOB, insulin on board" })}
        {:else if column === PeopleColumn.Cob}
          {@render heading("COB", sorts, { name: "COB, carbs on board" })}
        {:else if column === PeopleColumn.Reservoir}
          {@render heading("Reservoir", sorts)}
        {:else if column === PeopleColumn.PumpBattery}
          {@render heading("Pump battery", sorts)}
        {:else if column === PeopleColumn.Trackers}
          <div role="columnheader">Trackers</div>
        {:else if column === PeopleColumn.TimeInRanges && sorts}
          {@render rangesHeading(sorts)}
        {:else if column === PeopleColumn.TimeBelow}
          {@render heading(
            thresholds?.low != null ? belowLabel(thresholds.low) : "Below range",
            sorts,
            {
              align: "justify-end",
              sub: thresholds?.veryLow != null ? belowLabel(thresholds.veryLow) : "Very low",
            }
          )}
        {:else if column === PeopleColumn.TimeAbove}
          {@render heading(
            thresholds?.high != null ? aboveLabel(thresholds.high) : "Above range",
            sorts,
            {
              align: "justify-end",
              sub: thresholds?.veryHigh != null ? aboveLabel(thresholds.veryHigh) : "Very high",
            }
          )}
        {:else if column === PeopleColumn.TimeInRangeChange}
          {@render heading("TIR change", sorts, {
            align: "justify-end",
            name: "TIR change: the change in time in range from the previous period, in points",
          })}
        {:else if column === PeopleColumn.Goals}
          {@render heading("Goals", sorts, {
            name: onSort ? "Goals, sort by goals not met" : undefined,
            title: ownDaysNote(),
          })}
        {:else if column === PeopleColumn.HourlyProfile}
          <div role="columnheader" class="hidden flex-col @4xl:flex">
            <span>Glucose by hour</span>
            <span class="grid grid-cols-4 text-2xs" aria-hidden="true">
              {#each PROFILE_TICKS as hour (hour)}<span>{hourOfDay(hour)}</span>{/each}
            </span>
          </div>
        {:else if column === PeopleColumn.Gmi}
          {@render heading("GMI", sorts, {
            align: "justify-end",
            name: "GMI, glucose management indicator",
          })}
        {:else if column === PeopleColumn.Cv}
          {@render heading("CV", sorts, {
            align: "justify-end",
            name: "CV, coefficient of variation",
          })}
        {:else if column === PeopleColumn.Gri}
          {@render heading("GRI", sorts, {
            align: "justify-end",
            name: "GRI, Glycemia Risk Index",
          })}
        {:else if column === PeopleColumn.Wear}
          {@render heading("Sensor wear", sorts, {
            align: "justify-end",
            wrap: true,
            name:
              sufficientWear != null
                ? `Sensor wear, limited data under ${wholePercent(sufficientWear)}`
                : undefined,
          })}
        {/if}
      {/each}
    </div>
  </div>
{/snippet}

<div
  class="@container outline-none"
  role="region"
  aria-labelledby={labelledby}
  tabindex="-1"
  bind:this={root}
>
  <!-- Columns the roster is too narrow for scroll sideways, each row at the grid's full width. -->
  <div class="overflow-x-auto">
    <div
      role="table"
      aria-labelledby={labelledby}
      class="@2xl:min-w-(--people-min-width) @4xl:min-w-(--people-min-width-wide)"
      style:--people-columns={grid.template}
      style:--people-columns-wide={wideGrid.template}
      style:--people-min-width={grid.minWidth}
      style:--people-min-width-wide={wideGrid.minWidth}
      data-testid="people-table"
    >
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
              <ReviewRow person={line.person} cell={cellOf(line.person)} {columns} />
            {:else}
              <PersonRow person={line.person} {columns} />
            {/if}
          {/each}
        </Tooltip.Provider>
      </div>
    </div>
  </div>
</div>
