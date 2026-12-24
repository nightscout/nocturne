import { describe, expect, it } from "vitest";
import { makePerson } from "./people-fixtures.js";
import { sharedThresholds } from "./wall-thresholds.js";

const common = { urgentLow: 54, low: 70, high: 180, urgentHigh: 250 };
const wall = (second: Partial<typeof common>) => [
  makePerson({ slug: "amy", thresholds: common }),
  makePerson({ slug: "bob", thresholds: { ...common, ...second } }),
];

describe("sharedThresholds", () => {
  it("gives the thresholds that all people hold", () => {
    expect(sharedThresholds(wall({}))).toEqual({
      urgentLow: 54,
      low: 70,
      high: 180,
      urgentHigh: 250,
    });
  });

  it.each([
    ["urgent low", { urgentLow: 60 }],
    ["low", { low: 80 }],
    ["high", { high: 160 }],
    ["urgent high", { urgentHigh: 300 }],
  ])("gives none when two people differ only in the %s threshold", (_name, second) => {
    expect(sharedThresholds(wall(second))).toBeNull();
  });
});
