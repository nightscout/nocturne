import {
  PeopleColumn,
  PeopleSortColumn,
  PeopleSortDirection,
  type PeopleSort,
} from "@nocturne/api-client";
import type { Lens } from "./review-lens.js";

/**
 * Every column of each lens, in the order the table shows them. `PeopleColumns` in the API holds
 * the same sets.
 */
export const LENS_COLUMNS: Record<Lens, readonly PeopleColumn[]> = {
  now: [
    PeopleColumn.Glucose,
    PeopleColumn.ReadingAge,
    PeopleColumn.RecentGlucose,
    PeopleColumn.Alerts,
    PeopleColumn.Iob,
    PeopleColumn.Cob,
    PeopleColumn.Reservoir,
    PeopleColumn.PumpBattery,
    PeopleColumn.Trackers,
  ],
  review: [
    PeopleColumn.TimeInRanges,
    PeopleColumn.TimeBelow,
    PeopleColumn.TimeAbove,
    PeopleColumn.TimeInRangeChange,
    PeopleColumn.Goals,
    PeopleColumn.HourlyProfile,
    PeopleColumn.Gmi,
    PeopleColumn.Cv,
    PeopleColumn.Gri,
    PeopleColumn.Wear,
  ],
};

/**
 * The columns a lens shows when the viewer chose none. The Now lens has no reading age: the glucose
 * column states the age of a reading that is not current.
 */
export const DEFAULT_COLUMNS: Record<Lens, readonly PeopleColumn[]> = {
  now: [
    PeopleColumn.Glucose,
    PeopleColumn.RecentGlucose,
    PeopleColumn.Alerts,
    PeopleColumn.Iob,
    PeopleColumn.Cob,
    PeopleColumn.Reservoir,
    PeopleColumn.PumpBattery,
  ],
  review: [
    PeopleColumn.TimeInRanges,
    PeopleColumn.TimeBelow,
    PeopleColumn.TimeInRangeChange,
    PeopleColumn.HourlyProfile,
    PeopleColumn.Gmi,
    PeopleColumn.Cv,
    PeopleColumn.Wear,
  ],
};

/** The columns of `columns` that `lens` has, each once, in the table's order. */
export function columnsIn(lens: Lens, columns: readonly PeopleColumn[]): PeopleColumn[] {
  return LENS_COLUMNS[lens].flatMap((column) => (columns.includes(column) ? [column] : []));
}

/** `columns` with `column` shown or not, in the table's order. */
export function withColumn(
  lens: Lens,
  columns: readonly PeopleColumn[],
  column: PeopleColumn,
  shown: boolean
): PeopleColumn[] {
  return LENS_COLUMNS[lens].flatMap((each) =>
    (each === column ? shown : columns.includes(each)) ? [each] : []
  );
}

export function isDefaultColumns(lens: Lens, columns: readonly PeopleColumn[]): boolean {
  return encodeColumns(columns) === encodeColumns(DEFAULT_COLUMNS[lens]);
}

const SEPARATOR = ".";

function kebab(value: string): string {
  return value.replace(
    /[A-Z]/g,
    (letter, at: number) => (at > 0 ? "-" : "") + letter.toLowerCase()
  );
}

/** The columns as an address names them. */
export function encodeColumns(columns: readonly PeopleColumn[]): string {
  return columns.map(kebab).join(SEPARATOR);
}

/** The columns an address names, of either lens, without any word it cannot read. */
export function decodeColumns(text: string): PeopleColumn[] {
  const words = text.split(SEPARATOR);
  return Object.values(PeopleColumn).flatMap((column) =>
    words.includes(kebab(column)) ? [column] : []
  );
}

/** Shown only where the table is at its widest: the columns that draw a chart. */
const WIDE_ONLY: ReadonlySet<PeopleColumn> = new Set([
  PeopleColumn.RecentGlucose,
  PeopleColumn.HourlyProfile,
]);

export function isWideOnly(column: PeopleColumn): boolean {
  return WIDE_ONLY.has(column);
}

/** Each column's narrowest and widest width on the grid, in rem. */
const WIDTHS: Record<PeopleColumn, readonly [number, number]> = {
  [PeopleColumn.Glucose]: [9, 9],
  [PeopleColumn.ReadingAge]: [6.5, 6.5],
  [PeopleColumn.RecentGlucose]: [10, 10],
  [PeopleColumn.Alerts]: [3, 3],
  [PeopleColumn.Iob]: [4.5, 4.5],
  [PeopleColumn.Cob]: [3, 3],
  [PeopleColumn.Reservoir]: [4, 4],
  [PeopleColumn.PumpBattery]: [4.5, 4.5],
  [PeopleColumn.Trackers]: [10, 10],
  [PeopleColumn.TimeInRanges]: [8, 11],
  [PeopleColumn.TimeBelow]: [4, 4],
  [PeopleColumn.TimeAbove]: [4.5, 4.5],
  [PeopleColumn.TimeInRangeChange]: [4.5, 4.5],
  [PeopleColumn.Goals]: [5, 5],
  [PeopleColumn.HourlyProfile]: [7.5, 7.5],
  [PeopleColumn.Gmi]: [3.5, 3.5],
  [PeopleColumn.Cv]: [3, 3],
  [PeopleColumn.Gri]: [3, 3],
  [PeopleColumn.Wear]: [3.5, 3.5],
};

/**
 * The person column's narrowest width, the gap between columns and a row's side padding (ROW_GRID),
 * in rem.
 */
const PERSON_MIN = 8;
const GAP = 0.75;
const PADDING = 1.5;

export interface RowGrid {
  /** The grid's columns: the person, then each column shown. */
  template: string;
  /** The width under which the grid does not fit and the table scrolls sideways. */
  minWidth: string;
}

/**
 * The grid of the rows that show `columns`; the widest layout where `wide`, else without the
 * wide-only columns.
 */
export function rowGrid(columns: readonly PeopleColumn[], wide: boolean): RowGrid {
  const shown = columns.filter((column) => wide || !isWideOnly(column));
  const tracks = shown.map((column) => {
    const [min, max] = WIDTHS[column];
    return min === max ? `${min}rem` : `minmax(${min}rem,${max}rem)`;
  });
  const fixed = shown.reduce((sum, column) => sum + WIDTHS[column][0], 0);
  return {
    template: [`minmax(${PERSON_MIN}rem,1fr)`, ...tracks].join(" "),
    minWidth: `${PERSON_MIN + fixed + GAP * shown.length + PADDING}rem`,
  };
}

const ASCENDING = PeopleSortDirection.Ascending;
const DESCENDING = PeopleSortDirection.Descending;

/** How a column's heading sorts the list. */
export interface ColumnSort {
  /** The sort a press on the heading asks for. */
  column: PeopleSortColumn;
  /** The direction of the first press. */
  first: PeopleSortDirection;
  /** The sorts the heading marks as its own: `column`, and the bands its label also names. */
  owns: readonly PeopleSortColumn[];
}

function sortOf(
  column: PeopleSortColumn,
  first = ASCENDING,
  owns: readonly PeopleSortColumn[] = [column]
): ColumnSort {
  return { column, first, owns };
}

export const NAME_SORT = sortOf(PeopleSortColumn.Name);

const BELOW_SORTS = [PeopleSortColumn.TimeBelow, PeopleSortColumn.TimeVeryLow];
const ABOVE_SORTS = [PeopleSortColumn.TimeAbove, PeopleSortColumn.TimeVeryHigh];
/** The sorts of the Goals column, which the overview's figures decide, not the review's. */
export const GOAL_SORTS: readonly PeopleSortColumn[] = [
  PeopleSortColumn.GoalsNotMet,
  PeopleSortColumn.GoalsMet,
];

/** The sort of each column with a sortable heading. The chart and tracker columns have none. */
const COLUMN_SORTS: Partial<Record<PeopleColumn, ColumnSort>> = {
  [PeopleColumn.Glucose]: sortOf(PeopleSortColumn.Glucose),
  [PeopleColumn.ReadingAge]: sortOf(PeopleSortColumn.ReadingAge),
  [PeopleColumn.Alerts]: sortOf(PeopleSortColumn.Alerts),
  [PeopleColumn.Iob]: sortOf(PeopleSortColumn.Iob, DESCENDING),
  [PeopleColumn.Cob]: sortOf(PeopleSortColumn.Cob, DESCENDING),
  [PeopleColumn.Reservoir]: sortOf(PeopleSortColumn.Reservoir),
  [PeopleColumn.PumpBattery]: sortOf(PeopleSortColumn.PumpBattery),
  [PeopleColumn.TimeBelow]: sortOf(PeopleSortColumn.TimeBelow, DESCENDING, BELOW_SORTS),
  [PeopleColumn.TimeAbove]: sortOf(PeopleSortColumn.TimeAbove, DESCENDING, ABOVE_SORTS),
  [PeopleColumn.TimeInRangeChange]: sortOf(PeopleSortColumn.TimeInRangeChange),
  [PeopleColumn.Goals]: sortOf(PeopleSortColumn.GoalsNotMet, DESCENDING, GOAL_SORTS),
  [PeopleColumn.Gmi]: sortOf(PeopleSortColumn.Gmi),
  [PeopleColumn.Cv]: sortOf(PeopleSortColumn.Cv),
  [PeopleColumn.Gri]: sortOf(PeopleSortColumn.Gri, DESCENDING),
  [PeopleColumn.Wear]: sortOf(PeopleSortColumn.Wear),
};

/**
 * The sort of `column`'s heading among the columns `shown`. The Time in ranges heading takes the
 * Glycemia Risk Index and owns time in range, with each band of its bar that no column shown has a
 * heading for.
 */
export function columnSort(
  column: PeopleColumn,
  shown: readonly PeopleColumn[]
): ColumnSort | undefined {
  if (column !== PeopleColumn.TimeInRanges) return COLUMN_SORTS[column];
  return sortOf(PeopleSortColumn.Gri, DESCENDING, [
    PeopleSortColumn.TimeInRange,
    ...(shown.includes(PeopleColumn.Gri) ? [] : [PeopleSortColumn.Gri]),
    ...(shown.includes(PeopleColumn.TimeBelow) ? [] : BELOW_SORTS),
    ...(shown.includes(PeopleColumn.TimeAbove) ? [] : ABOVE_SORTS),
  ]);
}

/**
 * Every sort the headings of `columns` own, each in both directions, the first press first, in the
 * table's order.
 */
export function headingSorts(columns: readonly PeopleColumn[]): PeopleSort[] {
  const headings = [NAME_SORT, ...columns.flatMap((column) => columnSort(column, columns) ?? [])];
  return headings.flatMap(({ first, owns }) =>
    owns.flatMap((column) => [
      { column, direction: first },
      { column, direction: first === ASCENDING ? DESCENDING : ASCENDING },
    ])
  );
}

/**
 * What a sort select offers for `columns`: no sort, then `sort` if the headings do not reach it,
 * then the heading sorts.
 */
export function sortChoices(
  columns: readonly PeopleColumn[],
  sort: PeopleSort | null
): (PeopleSort | null)[] {
  const listed = headingSorts(columns);
  const reached = listed.some(
    (each) => each.column === sort?.column && each.direction === sort.direction
  );
  const kept = sort && !reached ? [sort] : [];
  return [null, ...kept, ...listed];
}

/** Every sort column a lens can sort by: its own columns' sorts, and the name. */
export function lensSortColumns(lens: Lens): PeopleSortColumn[] {
  const sorts = headingSorts(LENS_COLUMNS[lens]);
  return [...new Set(sorts.map(({ column }) => column))];
}
