import { describe, expect, it } from "vitest";
import { minutesText } from "#lib/utils/count-phrases.svelte.js";
import { wholeDaysText } from "./vocabulary-words.svelte.js";
import { lastRangeText, rangeText } from "./workspace.svelte.js";

describe("a day count in a report phrase", () => {
  it.each([
    [24, "1 day"],
    [47, "1 day"],
    [72, "3 days"],
  ])("writes %i hours as %s", (hours, text) => {
    expect(wholeDaysText(hours)).toBe(text);
  });

  it.each([
    [1440, "1 day"],
    [4320, "3 days"],
  ])("writes %i minutes as %s", (minutes, text) => {
    expect(minutesText(minutes)).toBe(text);
  });

  it.each([
    [24, "the last 1 day", "over the last 1 day"],
    [72, "the last 3 days", "over the last 3 days"],
    [1, "the last 1 hour", "over the last 1 hour"],
    [5, "the last 5 hours", "over the last 5 hours"],
  ])(
    "writes a %i hour range outside the presets with its count",
    (hours, last, over) => {
      expect(lastRangeText(hours, [])).toBe(last);
      expect(rangeText(hours, [])).toBe(over);
    }
  );
});
