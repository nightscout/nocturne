import { afterEach, describe, expect, it } from "vitest";
import { PeopleSortColumn, PeopleSortDirection, type PeopleSort } from "@nocturne/api-client";
import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
import { SORT_COLUMNS } from "./people-query.js";
import { RANGE_SORTS, SORT_CHOICES, sortChoiceLabel, sortColumnName } from "./people-sort-text.svelte.js";

const ascending = (column: PeopleSortColumn): PeopleSort => ({ column, direction: PeopleSortDirection.Ascending });
const descending = (column: PeopleSortColumn): PeopleSort => ({ column, direction: PeopleSortDirection.Descending });

afterEach(() => {
  glucoseUnits.current = "mg/dl";
});

describe("the sorts a select offers", () => {
  it("offers each lens only the columns that lens can sort by", () => {
    for (const lens of ["now", "review"] as const) {
      for (const choice of SORT_CHOICES[lens]) expect(SORT_COLUMNS[lens]).toContain(choice.column);
    }
    for (const choice of RANGE_SORTS) expect(SORT_CHOICES.review).toContainEqual(choice);
  });

  it("names every column", () => {
    for (const column of Object.values(PeopleSortColumn)) expect(sortColumnName(column)).toMatch(/\S/);
  });

  it("names a glucose band by its edge where the review gives it, and by a word where it does not", () => {
    expect(sortColumnName(PeopleSortColumn.TimeBelow)).toBe("Below range");
    expect(sortColumnName(PeopleSortColumn.TimeVeryLow)).toBe("Very low");
    expect(sortColumnName(PeopleSortColumn.TimeAbove)).toBe("Above range");
    expect(sortColumnName(PeopleSortColumn.TimeVeryHigh)).toBe("Very high");

    const thresholds = { veryLow: 54, low: 70, high: 180, veryHigh: 250 };
    expect(sortColumnName(PeopleSortColumn.TimeBelow, thresholds)).toBe("Below 70");
    expect(sortColumnName(PeopleSortColumn.TimeVeryLow, thresholds)).toBe("Below 54");
    expect(sortColumnName(PeopleSortColumn.TimeAbove, thresholds)).toBe("Above 180");
    expect(sortColumnName(PeopleSortColumn.TimeVeryHigh, thresholds)).toBe("Above 250");
  });

  it("names no sort as the API's own order, flagged people first only where the API puts them first", () => {
    expect(sortChoiceLabel(null, true)).toBe("Flagged first, then by name");
    expect(sortChoiceLabel(null, false)).toBe("By name");
  });

  it("names a sort by its column and its direction, a name by the alphabet", () => {
    expect(sortChoiceLabel(ascending(PeopleSortColumn.Name), true)).toBe("Name, A to Z");
    expect(sortChoiceLabel(descending(PeopleSortColumn.Name), true)).toBe("Name, Z to A");
    expect(sortChoiceLabel(ascending(PeopleSortColumn.Glucose), true)).toBe("Glucose, lowest first");
    expect(sortChoiceLabel(descending(PeopleSortColumn.TimeBelow), true, { low: 70 })).toBe("Below 70, highest first");
  });
});
