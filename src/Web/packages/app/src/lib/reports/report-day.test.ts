import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { getLocalTimeZone } from "@internationalized/date";
import { page } from "$app/state";
import { reportDay, reportInstants, reportTimeZone, reportToday, reportYear } from "./report-day";

vi.mock("$app/state", () => ({ page: { data: {} } }));

describe("the days of a report", () => {
  beforeEach(() => {
    vi.useFakeTimers({ toFake: ["Date"], now: Date.UTC(2026, 2, 15, 10, 30) });
  });
  afterEach(() => {
    vi.useRealTimers();
    page.data = {};
  });

  it("are the patient's, whatever the viewer's date is", () => {
    page.data = { reportTimeZone: "Pacific/Kiritimati" };
    expect(reportToday()).toBe("2026-03-16");
    page.data = { reportTimeZone: "Pacific/Niue" };
    expect(reportToday()).toBe("2026-03-14");
  });

  it("are the viewer's where the shell has no zone, or one this browser does not know", () => {
    expect(reportTimeZone()).toBe(getLocalTimeZone());
    page.data = { reportTimeZone: "Middle/Earth" };
    expect(reportTimeZone()).toBe(getLocalTimeZone());
  });

  it("span from the first midnight to the one after the last, over a clock change", () => {
    page.data = { reportTimeZone: "Europe/Berlin" };
    expect(reportInstants({ from: "2026-03-28", to: "2026-03-29" })).toEqual({
      from: new Date("2026-03-27T23:00:00Z"),
      to: new Date("2026-03-29T22:00:00Z"),
    });
  });

  it("place an instant on the patient's day", () => {
    page.data = { reportTimeZone: "Pacific/Kiritimati" };
    expect(reportDay(new Date("2026-03-15T10:30:00Z"))).toBe("2026-03-16");
  });

  it("make a whole year", () => {
    page.data = { reportTimeZone: "UTC" };
    expect(reportYear(2025)).toEqual({
      from: new Date("2025-01-01T00:00:00Z"),
      to: new Date("2026-01-01T00:00:00Z"),
      label: "2025",
    });
  });
});
