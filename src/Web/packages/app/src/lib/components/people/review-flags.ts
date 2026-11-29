import {
  TenantOverviewAttentionKind,
  type TenantOverviewItem,
  type TenantOverviewRuleReason,
} from "@nocturne/api-client";

/** The Review cells a period flag can be about. */
export type FlaggedCell = "ranges" | "below" | "veryLow" | "gmi" | "cv" | "wear";

const GLUCOSE_STATISTICS = "glucose_statistics";

/** The cell that shows each fact of the glucose statistics a flag rule can read over a period. */
const CELL_OF_FIELD: Record<string, FlaggedCell> = {
  timeInRangePercent: "ranges",
  timeAbove: "ranges",
  timeVeryHigh: "ranges",
  timeBelow: "below",
  timeVeryLow: "veryLow",
  gmi: "gmi",
  cv: "cv",
  sensorWornPercent: "wear",
};

export type CellFlags = Partial<Record<FlaggedCell, TenantOverviewRuleReason[]>>;

/**
 * The period flags the API gave the person, by the Review cell that shows the fact each is about. Only a flag read
 * over the period the cells show marks one: a 30-day flag beside 14-day figures would mark a figure it was not read
 * from. The reason under the name states every flag either way.
 */
export function cellFlags(person: TenantOverviewItem, days: number): CellFlags {
  const flags: CellFlags = {};
  for (const reason of person.attention ?? []) {
    const rule = reason.rule;
    if (reason.kind !== TenantOverviewAttentionKind.FlagRule || !rule || rule.days !== days) continue;
    if (rule.dataset !== GLUCOSE_STATISTICS) continue;
    const cell = CELL_OF_FIELD[rule.field ?? ""];
    if (cell) (flags[cell] ??= []).push(rule);
  }
  return flags;
}
