import { describe, expect, it } from "vitest";
import { zonedTicks } from "./zoned-ticks";

const HOUR = 3_600_000;
const read = (from: string, hours: number, zone: string, count = 7) => {
  const start = Date.parse(from);
  return zonedTicks([start, start + hours * HOUR], zone, count).map((t) => ({
    at: new Date(t.mills).toISOString().slice(0, 16),
    midnight: t.midnight,
  }));
};

describe("zonedTicks", () => {
  it("falls on the round hours of the zone, with the day's start as its midnight", () => {
    // A day of Kathmandu, 5:45 ahead of UTC.
    expect(read("2026-03-14T18:15:00Z", 24, "Asia/Kathmandu")).toEqual(
      [
        ["2026-03-14T18:15", true],
        ["2026-03-14T21:15", false],
        ["2026-03-15T00:15", false],
        ["2026-03-15T03:15", false],
        ["2026-03-15T06:15", false],
        ["2026-03-15T09:15", false],
        ["2026-03-15T12:15", false],
        ["2026-03-15T15:15", false],
        ["2026-03-15T18:15", true],
      ].map(([at, midnight]) => ({ at, midnight }))
    );
  });

  it("stays on the midnights over a clock change", () => {
    // Berlin goes from UTC+1 to UTC+2 on 29 March.
    expect(read("2026-03-27T23:00:00Z", 71, "Europe/Berlin", 3)).toEqual([
      { at: "2026-03-27T23:00", midnight: true },
      { at: "2026-03-28T23:00", midnight: true },
      { at: "2026-03-29T22:00", midnight: true },
      { at: "2026-03-30T22:00", midnight: true },
    ]);
  });

  it("has one tick for a time that the clock leaves out and the time after it", () => {
    // Berlin has no 02:00 on 29 March: 03:00 follows 01:59.
    const ticks = read("2026-03-28T23:00:00Z", 5, "Europe/Berlin", 5).map((t) => t.at);
    expect(ticks).toEqual([
      "2026-03-28T23:00",
      "2026-03-29T00:00",
      "2026-03-29T01:00",
      "2026-03-29T02:00",
      "2026-03-29T03:00",
      "2026-03-29T04:00",
    ]);
  });

  it("marks the start of a day that has no 00:00", () => {
    // Beirut goes from 00:00 to 01:00 on 29 March 2026.
    expect(read("2026-03-28T22:00:00Z", 23, "Asia/Beirut").slice(0, 2)).toEqual([
      { at: "2026-03-28T22:00", midnight: true },
      { at: "2026-03-29T00:00", midnight: false },
    ]);
  });
});
