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
        { time: at(22), insulin: 2 },
      ],
      carbMarkers: [
        { time: at(22), carbs: 20 },
        { time: at(18), carbs: 10 },
      ],
      deviceEventMarkers: [
        { time: at(18), notes: "early" },
        { time: at(22), notes: "late" },
      ],
      systemEventMarkers: [
        { time: at(18), description: "early" },
        { time: at(22), description: "late" },
      ],
    }),
    range: { from: date(0), to: date(60) },
  }).finders;
}

describe("nearby marker finders", () => {
  it("return the marker nearest the time", () => {
    const f = finders();

    expect(f.findNearbyBolus(date(19))?.insulin).toBe(1);
    expect(f.findNearbyBolus(date(21))?.insulin).toBe(2);
    expect(f.findNearbyCarbs(date(19))?.carbs).toBe(10);
    expect(f.findNearbyCarbs(date(21))?.carbs).toBe(20);
    expect(f.findNearbyDeviceEvent(date(19))?.notes).toBe("early");
    expect(f.findNearbyDeviceEvent(date(21))?.notes).toBe("late");
    expect(f.findNearbySystemEvent(date(19))?.description).toBe("early");
    expect(f.findNearbySystemEvent(date(21))?.description).toBe("late");
  });

  it("return the earlier marker on a tie, whatever the array order", () => {
    const f = finders();

    expect(f.findNearbyBolus(date(20))?.insulin).toBe(1);
    expect(f.findNearbyCarbs(date(20))?.carbs).toBe(10);
    expect(f.findNearbyDeviceEvent(date(20))?.notes).toBe("early");
    expect(f.findNearbySystemEvent(date(20))?.description).toBe("early");
  });

  it("find nothing a full proximity window or more away", () => {
    const f = finders();

    expect(f.findNearbyBolus(date(27))).toBeUndefined();
    expect(f.findNearbyCarbs(date(27))).toBeUndefined();
    expect(f.findNearbyDeviceEvent(date(27))).toBeUndefined();
    expect(f.findNearbySystemEvent(date(27))).toBeUndefined();
  });
});
