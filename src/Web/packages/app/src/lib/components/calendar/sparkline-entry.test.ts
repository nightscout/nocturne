import { describe, expect, it } from "vitest";
import { sparklineEntries } from "./sparkline-entry.js";

describe("sparklineEntries", () => {
  it("keeps where a run starts, and leaves out an entry without a time or a value", () => {
    expect(
      sparklineEntries([{ mills: 1, mgdl: 90, startsRun: true }, { mills: 2 }, { mgdl: 3 }])
    ).toEqual([{ mills: 1, mgdl: 90, startsRun: true }]);
    expect(sparklineEntries(undefined)).toEqual([]);
  });
});
