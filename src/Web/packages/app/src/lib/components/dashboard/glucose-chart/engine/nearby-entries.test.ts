import { describe, expect, it } from "vitest";
import { findNearbyEntries } from "./nearby-entries";

const at = new Date("2026-01-01T12:00:00Z");
const minutes = (count: number) => new Date(at.getTime() + count * 60_000);

describe("findNearbyEntries", () => {
  it("names the records behind the markers less than five minutes away, by their kind", () => {
    expect(
      findNearbyEntries(
        [
          [
            "bolus",
            [
              { recordId: "early", time: minutes(-5) },
              { recordId: "b1", time: minutes(-4) },
              { recordId: "b2", time: minutes(4) },
              { recordId: "late", time: minutes(5) },
            ],
          ],
          ["note", [{ recordId: "n1", time: at }]],
        ],
        at
      )
    ).toEqual([
      { kind: "bolus", id: "b1" },
      { kind: "bolus", id: "b2" },
      { kind: "note", id: "n1" },
    ]);
  });

  it("names a record with two markers once, and none for a marker with no record", () => {
    expect(
      findNearbyEntries(
        [
          [
            "carbs",
            [
              { recordId: "c1", time: at },
              { recordId: "c1", time: minutes(1) },
              { time: at },
              { recordId: null, time: at },
            ],
          ],
        ],
        at
      )
    ).toEqual([{ kind: "carbs", id: "c1" }]);
  });
});
