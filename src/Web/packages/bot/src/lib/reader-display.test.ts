import { afterAll, beforeAll, describe, expect, it, onTestFinished, vi } from "vitest";
import { cardFields } from "../cards/card.test-utils.js";
import { AlertCard } from "../cards/alert.js";
import { clockTime, readerDisplay } from "./reader-display.js";

const READ_AT = "2026-01-15T03:05:00Z";
const MINUTE = 60_000;

/** ICU puts a narrow no-break space before AM and PM. */
const plain = (text: string | null) => text?.replace(/\u202f/g, " ");

describe("clockTime on a server in another time zone than the site", () => {
  const before = process.env.TZ;

  beforeAll(() => {
    process.env.TZ = "Asia/Tokyo";
  });

  afterAll(() => {
    if (before === undefined) delete process.env.TZ;
    else process.env.TZ = before;
  });

  it("runs with the server's time zone changed", () => {
    expect(new Date(READ_AT).getHours()).toBe(12);
  });

  it.each([
    ["America/New_York", "10:05 PM, New York time"],
    ["Europe/London", "3:05 AM, London time"],
    ["America/Argentina/Buenos_Aires", "12:05 AM, Buenos Aires time"],
    ["Etc/GMT-2", "5:05 AM, GMT+2"],
    ["Etc/UTC", "3:05 AM, UTC"],
    ["UTC", "3:05 AM, UTC"],
    [undefined, "3:05 AM, UTC"],
    ["Not/AZone", "3:05 AM, UTC"],
  ])("writes the time in %s with the zone named", (timeZone, expected) => {
    expect(
      plain(clockTime(READ_AT, { timeZone }, { sentAt: new Date(READ_AT), locale: "en-US" }))
    ).toBe(expected);
  });

  it("follows the zone's summer time", () => {
    const at = "2026-07-15T03:05:00Z";
    expect(
      plain(
        clockTime(at, { timeZone: "America/New_York" }, { sentAt: new Date(at), locale: "en-US" })
      )
    ).toBe("11:05 PM, New York time");
  });

  it.each([undefined, "", "yesterday"])("writes no time for %j", (at) => {
    expect(clockTime(at, { timeZone: "America/New_York" })).toBeNull();
  });

  // Midnight in New York is 05:00 UTC, and 14:00 in Tokyo, the server's own zone.
  it.each([
    ["on the day of the message", "2026-01-15T05:00:00Z", "2026-01-16T04:59:00Z", "12:00 AM"],
    ["on the day before it", "2026-01-15T04:59:00Z", "2026-01-15T05:00:00Z", "Jan 14, 11:59 PM"],
    ["on the day after it", "2026-01-15T05:00:00Z", "2026-01-15T04:59:00Z", "Jan 15, 12:00 AM"],
    ["a year before it", "2025-01-15T15:00:00Z", "2026-01-15T15:00:00Z", "Jan 15, 10:00 AM"],
  ])("dates a time by the site's days when it is %s", (_when, at, sentAt, expected) => {
    expect(
      plain(
        clockTime(
          at,
          { timeZone: "America/New_York" },
          { sentAt: new Date(sentAt), locale: "en-US" }
        )
      )
    ).toBe(`${expected}, New York time`);
  });

  it.each([
    ["en-US", "h23", "2026-01-15T00:05:00Z", "00:05, UTC"],
    ["en-US", "h23", "2026-01-15T22:05:00Z", "22:05, UTC"],
    ["en-US", undefined, "2026-01-15T22:05:00Z", "10:05 PM, UTC"],
    ["en-GB", "h12", "2026-01-15T00:05:00Z", "12:05 am, UTC"],
    ["en-GB", undefined, "2026-01-15T22:05:00Z", "22:05, UTC"],
  ] as const)("writes a time in %s on the %s clock", (locale, hourCycle, at, expected) => {
    expect(plain(clockTime(at, { hourCycle }, { sentAt: new Date(at), locale }))).toBe(expected);
  });

  it.each([
    ["12", 5 * MINUTE, "10:05 PM, New York time"],
    ["24", 5 * MINUTE, "22:05, New York time"],
    ["24", 24 * 60 * MINUTE, "Jan 14, 22:05, New York time"],
  ])(
    "writes the alert card's reading on the %s-hour clock, %i ms later",
    (timeFormat, later, time) => {
      vi.useFakeTimers({ now: new Date(READ_AT).getTime() + later });
      onTestFinished(() => void vi.useRealTimers());
      const card = AlertCard({
        payload: {
          severity: "critical",
          tenantId: "11111111-1111-1111-1111-111111111111",
          excursionId: "33333333-3333-3333-3333-333333333333",
          ruleName: "Urgent low",
          subjectName: "Alex",
          glucoseValue: 54,
          readingTimestamp: READ_AT,
        },
        recipient: {
          canSetTherapy: false,
          canChangeRule: false,
          hasFullAccess: false,
          display: readerDisplay({ timeZone: "America/New_York", timeFormat }),
        },
      });

      expect(cardFields(card).map(plain)).toEqual([`Time: ${time}`]);
    }
  );
});

describe("readerDisplay", () => {
  it.each([
    ["Mmol", "mmol/L"],
    ["MgDl", "mg/dL"],
    ["Stones", "mg/dL"],
    [undefined, "mg/dL"],
  ])("reads the units %s as %s", (glucoseUnits, unit) => {
    expect(readerDisplay({ glucoseUnits }).unit).toBe(unit);
  });

  it.each([
    ["12", "h12"],
    ["24", "h23"],
    ["25", undefined],
    [undefined, undefined],
  ])("reads the clock %s as %s", (timeFormat, hourCycle) => {
    expect(readerDisplay({ timeFormat }).hourCycle).toBe(hourCycle);
  });
});
