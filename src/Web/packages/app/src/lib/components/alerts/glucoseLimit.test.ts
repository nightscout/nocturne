import { describe, expect, it } from "vitest";
import { convertFromDisplayUnits } from "#lib/utils/formatting.js";
import { isOutOfReach, isReportedGlucose } from "./glucoseLimit";

describe("glucose limits", () => {
  it.each([
    ["<", 0, true],
    ["<", 39, true],
    ["<=", 39, true],
    ["<", 40, false],
    ["<", 1000, false],
    [">", 0, false],
    [">", 400, false],
    [">", 401, true],
    [">=", 401, true],
    ["==", 39, true],
    ["==", 100, false],
    ["==", 401, true],
  ])("glucose %s %d is out of reach: %s", (operator, limit, expected) => {
    expect(isOutOfReach(operator, limit)).toBe(expected);
  });

  it.each([
    [2.1, false],
    [2.2, true],
    [22.2, true],
    [22.3, false],
  ])("takes %d mmol/L by its shown value: %s", (typed, expected) => {
    expect(isReportedGlucose(convertFromDisplayUnits(typed, "mmol"))).toBe(expected);
  });

  it("does not take a field without a number", () => {
    expect(isReportedGlucose(Number.NaN)).toBe(false);
  });
});
