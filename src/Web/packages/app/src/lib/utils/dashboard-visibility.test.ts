import { describe, expect, it } from "vitest";
import { DashboardVisibility, NotificationUrgency } from "#lib/api/index.js";
import {
  readDashboardVisibility,
  shownAtVisibility,
} from "./dashboard-visibility.js";

const { Off, Always, Info, Warn, Hazard, Urgent } = DashboardVisibility;

const REACHED = [
  null,
  NotificationUrgency.Info,
  NotificationUrgency.Warn,
  NotificationUrgency.Hazard,
  NotificationUrgency.Urgent,
];

// Rows are the thresholds; columns are none, Info, Warn, Hazard, Urgent reached.
const SHOWN: [DashboardVisibility, boolean[]][] = [
  [Off, [false, false, false, false, false]],
  [Always, [true, true, true, true, true]],
  [Info, [false, true, true, true, true]],
  [Warn, [false, false, true, true, true]],
  [Hazard, [false, false, false, true, true]],
  [Urgent, [false, false, false, false, true]],
];

describe("shownAtVisibility", () => {
  for (const [visibility, expected] of SHOWN) {
    it(`${visibility} shows for the reached urgencies it should`, () => {
      expect(
        REACHED.map((reached) => shownAtVisibility(reached, visibility))
      ).toEqual(expected);
    });
  }

  it("reads an undefined reached urgency as none", () => {
    expect(shownAtVisibility(undefined, Info)).toBe(false);
    expect(shownAtVisibility(undefined, Always)).toBe(true);
  });
});

describe("readDashboardVisibility", () => {
  it("reads each stored value in any letter case", () => {
    expect(readDashboardVisibility("always")).toBe(Always);
    expect(readDashboardVisibility("info")).toBe(Info);
    expect(readDashboardVisibility("warn")).toBe(Warn);
    expect(readDashboardVisibility("hazard")).toBe(Hazard);
    expect(readDashboardVisibility("urgent")).toBe(Urgent);
    expect(readDashboardVisibility("off")).toBe(Off);
    expect(readDashboardVisibility("Warn")).toBe(Warn);
    expect(readDashboardVisibility("URGENT")).toBe(Urgent);
  });

  it("reads an empty, missing or unknown value as Always", () => {
    expect(readDashboardVisibility("")).toBe(Always);
    expect(readDashboardVisibility(undefined)).toBe(Always);
    expect(readDashboardVisibility(null)).toBe(Always);
    expect(readDashboardVisibility("severe")).toBe(Always);
  });
});
