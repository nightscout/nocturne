import { afterAll, beforeAll, describe, expect, it } from "vitest";
import { cardFields } from "../cards/card.test-utils.js";
import { AlertCard } from "../cards/alert.js";
import { clockTime, readerDisplay } from "./reader-display.js";

const READ_AT = "2026-01-15T03:05:00Z";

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
    expect(plain(clockTime(READ_AT, timeZone, "en-US"))).toBe(expected);
  });

  it("follows the zone's summer time", () => {
    expect(plain(clockTime("2026-07-15T03:05:00Z", "America/New_York", "en-US"))).toBe(
      "11:05 PM, New York time"
    );
  });

  it.each([undefined, "", "yesterday"])("writes no time for %j", (at) => {
    expect(clockTime(at, "America/New_York")).toBeNull();
  });

  it("dates the alert card's reading in the site's zone", () => {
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
        display: { unit: "mg/dL", timeZone: "America/New_York" },
      },
    });

    expect(cardFields(card)).toEqual([`Time: ${clockTime(READ_AT, "America/New_York")}`]);
  });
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
});
