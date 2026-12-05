import { describe, expect, it } from "vitest";
import { transformChartData } from "../transform.js";
import { createStaticChartView } from "./chart-data-view.svelte.js";

const MINUTE = 60_000;
const FROM = Date.UTC(2026, 0, 6, 0, 0);
const at = (minutes: number) => FROM + minutes * MINUTE;
const date = (minutes: number) => new Date(at(minutes));

function finders() {
  return createStaticChartView({
    data: transformChartData({
      maxBasalRate: 0,
      maxIob: 0,
      minIob: 0,
      maxCob: 0,
      bolusMarkers: [
        { time: at(18), insulin: 1 },
        { time: at(24), insulin: 2 },
      ],
      carbMarkers: [
        { time: at(18), carbs: 10 },
        { time: at(24), carbs: 20 },
      ],
      deviceEventMarkers: [
        { time: at(18), notes: "early" },
        { time: at(24), notes: "late" },
      ],
    }),
    range: { from: date(0), to: date(60) },
  }).finders;
}

describe("nearby marker finders", () => {
  it("return the marker nearest the time, the earlier one on a tie", () => {
    const f = finders();

    expect(f.findNearbyBolus(date(19))?.insulin).toBe(1);
    expect(f.findNearbyBolus(date(23))?.insulin).toBe(2);
    expect(f.findNearbyBolus(date(21))?.insulin).toBe(1);
    expect(f.findNearbyCarbs(date(19))?.carbs).toBe(10);
    expect(f.findNearbyCarbs(date(23))?.carbs).toBe(20);
    expect(f.findNearbyCarbs(date(21))?.carbs).toBe(10);
    expect(f.findNearbyDeviceEvent(date(19))?.notes).toBe("early");
    expect(f.findNearbyDeviceEvent(date(23))?.notes).toBe("late");
    expect(f.findNearbyDeviceEvent(date(21))?.notes).toBe("early");
  });

  it("find nothing a full proximity window or more away", () => {
    const f = finders();

    expect(f.findNearbyBolus(date(29))).toBeUndefined();
    expect(f.findNearbyCarbs(date(29))).toBeUndefined();
    expect(f.findNearbyDeviceEvent(date(29))).toBeUndefined();
  });
});
