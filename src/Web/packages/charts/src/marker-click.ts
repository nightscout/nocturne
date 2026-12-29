/**
 * A click on a marker, with the record behind it and the marker's own time: a food eaten later than
 * its meal has a marker of its own, for the record of the meal.
 */
export type MarkerClick = (recordId: string, time: Date) => void;
