import { describe, expect, it } from "vitest";
import supportedLocales from "@nocturne/locales";
import fixture from "@nocturne/web-test-sources/first-day-of-week";
import { RegionFormatPreference } from "@nocturne/api-client";
import { firstDayOfWeek } from "./calendar-date";

describe("first day of week parity with the backend", () => {
  it("lists every region the app offers and every display language", () => {
    expect(Object.keys(fixture).sort()).toEqual(
      [
        ...Object.values(RegionFormatPreference).filter((tag) => tag !== ""),
        ...supportedLocales,
      ].sort()
    );
  });

  it.each(Object.entries(fixture))("resolves %s to day %i as the C# table does", (tag, day) => {
    expect(firstDayOfWeek(tag)).toBe(day);
  });
});
