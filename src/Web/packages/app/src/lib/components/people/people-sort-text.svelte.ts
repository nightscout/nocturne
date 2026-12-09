import {
  PeopleSortColumn,
  PeopleSortDirection,
  type PeopleSort,
  type TenantReviewThresholds,
} from "@nocturne/api-client";
import type { Lens } from "./review-lens.js";
import { aboveLabel, belowLabel } from "./review-phrases.svelte.js";

const ASCENDING = PeopleSortDirection.Ascending;
const DESCENDING = PeopleSortDirection.Descending;

/** The sorts the Time in ranges menu offers; a click on the heading itself takes the first. */
export const RANGE_SORTS: PeopleSort[] = [
  { column: PeopleSortColumn.Gri, direction: DESCENDING },
  { column: PeopleSortColumn.TimeInRange, direction: ASCENDING },
  { column: PeopleSortColumn.TimeBelow, direction: DESCENDING },
  { column: PeopleSortColumn.TimeAbove, direction: DESCENDING },
];

/** The sorts a select offers for each lens, after the API's own order. */
export const SORT_CHOICES: Record<Lens, PeopleSort[]> = {
  now: [
    { column: PeopleSortColumn.Name, direction: ASCENDING },
    { column: PeopleSortColumn.Glucose, direction: ASCENDING },
    { column: PeopleSortColumn.Glucose, direction: DESCENDING },
    { column: PeopleSortColumn.ReadingAge, direction: DESCENDING },
    { column: PeopleSortColumn.Alerts, direction: DESCENDING },
    { column: PeopleSortColumn.Iob, direction: DESCENDING },
    { column: PeopleSortColumn.Cob, direction: DESCENDING },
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

/** A sort column's name. A glucose band is named by its edge where `thresholds`, the review's own, give it. */
export function sortColumnName(column: PeopleSortColumn, thresholds?: TenantReviewThresholds): string {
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
    case PeopleSortColumn.Iob:
      return "IOB";
    case PeopleSortColumn.Cob:
      return "COB";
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

/** A sort as a menu names it: its column and direction. */
export function sortLabel(sort: PeopleSort, thresholds?: TenantReviewThresholds): string {
  if (sort.column === PeopleSortColumn.Name) {
    return sort.direction === ASCENDING ? "Name, A to Z" : "Name, Z to A";
  }
  const name = sortColumnName(sort.column, thresholds);
  return sort.direction === ASCENDING ? `${name}, lowest first` : `${name}, highest first`;
}

/** A sort as a select names it. No sort is the API's own order, which puts flagged people first where `flaggedFirst`. */
export function sortChoiceLabel(
  choice: PeopleSort | null,
  flaggedFirst: boolean,
  thresholds?: TenantReviewThresholds
): string {
  if (!choice) return flaggedFirst ? "Flagged first, then by name" : "By name";
  return sortLabel(choice, thresholds);
}
