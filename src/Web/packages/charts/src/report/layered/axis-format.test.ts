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

  it.each([1, 3, 6])("name each date once over %s days", (days) => {
    const ticks = axisTimeTicks("day", kathmandu)!(over(midnight, midnight + days * 86_400_000));

    expect(ticks.map((at) => (at.getTime() - midnight) / 86_400_000)).toEqual(
      Array.from({ length: days + 1 }, (_, day) => day)
    );
  });

  it.each(["time_of_day", "offset"] as const)("are round minutes of a %s axis", (kind) => {
    // The scale's own ticks stand for a browser whose clock is not round in UTC.
    const elsewhere = Object.assign(over(toDomain(kind, 0), toDomain(kind, 1440)), {
      ticks: () => [toDomain(kind, 15)],
    });

    expect(axisTimeTicks(kind, kathmandu)!(elsewhere)).toEqual(
      [0, 180, 360, 540, 720, 900, 1080, 1260, 1440].map((minute) => toDomain(kind, minute))
    );
  });

  it("are the scale's own on an axis of numbers", () => {
    expect(axisTimeTicks("value", kathmandu)).toBeUndefined();
    expect(axisTimeTicks("lag", kathmandu)).toBeUndefined();
  });
});
