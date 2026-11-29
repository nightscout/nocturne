import { NotificationUrgency, TenantOverviewAttentionKind } from "@nocturne/api-client";
import { describe, expect, it } from "vitest";
import { makeRuleReason, ruleAttention } from "./flag-rule-fixtures.js";
import { makePerson } from "./people-fixtures.js";
import { cellFlags } from "./review-flags.js";

describe("the Review cells a period flag is about", () => {
  it("puts each glucose statistics flag on the cell that shows its fact", () => {
    const below = makeRuleReason({ field: "timeBelow" });
    const veryLow = makeRuleReason({ ruleId: "r2", field: "timeVeryLow" });
    const inRange = makeRuleReason({ ruleId: "r3", field: "timeInRangePercent" });
    const veryHigh = makeRuleReason({ ruleId: "r4", field: "timeVeryHigh" });
    const wear = makeRuleReason({ ruleId: "r5", field: "sensorWornPercent" });
    const person = makePerson({
      attention: [below, veryLow, inRange, veryHigh, wear].map((rule) => ruleAttention(rule)),
    });

    expect(cellFlags(person, 14)).toEqual({
      below: [below],
      veryLow: [veryLow],
      ranges: [inRange, veryHigh],
      wear: [wear],
    });
  });

  it("marks no cell for a flag that is not over a period, of another dataset, of a field no cell shows, or no rule", () => {
    const person = makePerson({
      attention: [
        ruleAttention(makeRuleReason({ days: undefined })),
        ruleAttention(makeRuleReason({ dataset: "pump" })),
        ruleAttention(makeRuleReason({ field: "mean" })),
        { kind: TenantOverviewAttentionKind.GlucoseOutOfRange, level: NotificationUrgency.Hazard },
      ],
    });

    expect(cellFlags(person, 14)).toEqual({});
  });

  it("marks a cell only for a flag read over the period the cells show", () => {
    const fortnight = makeRuleReason({ days: 14 });
    const month = makeRuleReason({ ruleId: "r2", days: 30 });
    const person = makePerson({ attention: [ruleAttention(fortnight), ruleAttention(month)] });

    expect(cellFlags(person, 14)).toEqual({ below: [fortnight] });
    expect(cellFlags(person, 30)).toEqual({ below: [month] });
    expect(cellFlags(person, 90)).toEqual({});
  });
});
