import { scaleTime } from "d3-scale";
import { describe, expect, it } from "vitest";
import { axisTimeTicks, formatAxisValue, formatPointerValue } from "./axis-format.js";
import { toDomain } from "./layered-layout.js";

const format = { locale: "en-US", hour12: true, timeZone: "Australia/Sydney" };

describe("a time axis's words", () => {
  it("names the day at local midnight and the clock time elsewhere", () => {
    const midnight = new Date("2026-11-03T00:00:00+11:00");
    const morning = new Date("2026-11-03T09:30:00+11:00");

    expect(formatAxisValue("time", midnight, format)).toBe("Nov 3");
    expect(formatAxisValue("time", morning, format)).toBe("9:30 AM");
  });

  it("gives the pointer's heading the day with the clock time", () => {
    expect(formatPointerValue("time", new Date("2026-11-03T09:30:00+11:00"), format)).toBe(
      "Nov 3, 9:30 AM"
    );
    expect(formatPointerValue("time_of_day", 570, format)).toBe(
      formatAxisValue("time_of_day", 570, format)
    );
  });
});

describe("a horizontal axis's ticks", () => {
  // 5:45 ahead of UTC, so the round times of no other clock are round there.
  const kathmandu = { ...format, hour12: false, timeZone: "Asia/Kathmandu" };
  const midnight = Date.parse("2026-03-15T00:00:00+05:45");
  const over = (from: number | Date, to: number | Date) =>
    scaleTime()
      .domain([new Date(from), new Date(to)])
      .range([0, 640]);

  it("are the round times of the report's zone", () => {
    const ticks = axisTimeTicks("time", kathmandu)!(over(midnight, midnight + 86_400_000));

    expect(ticks.map((at) => formatAxisValue("time", at, kathmandu))).toEqual([
      "Mar 15",
      "03:00",
      "06:00",
      "09:00",
      "12:00",
      "15:00",
      "18:00",
      "21:00",
      "Mar 16",
    ]);
  });

  it("are the midnights of the report's zone over days", () => {
    const ticks = axisTimeTicks("day", kathmandu)!(over(midnight, midnight + 6 * 86_400_000));

    expect(ticks.length).toBeGreaterThan(3);
    for (const at of ticks) expect((at.getTime() - midnight) % 86_400_000).toBe(0);
  });

  it("are round minutes of the day, whatever the zones", () => {
    const ticks = axisTimeTicks("time_of_day", kathmandu)!(
      over(toDomain("time_of_day", 0), toDomain("time_of_day", 1440))
    );

    expect(ticks.map((at) => formatAxisValue("time_of_day", at, kathmandu)).slice(0, 3)).toEqual(
      [0, 180, 360].map((minute) =>
        formatAxisValue("time_of_day", toDomain("time_of_day", minute), kathmandu)
      )
    );
  });

  it("are the scale's own on an axis of numbers", () => {
    expect(axisTimeTicks("value", kathmandu)).toBeUndefined();
    expect(axisTimeTicks("lag", kathmandu)).toBeUndefined();
  });
});
