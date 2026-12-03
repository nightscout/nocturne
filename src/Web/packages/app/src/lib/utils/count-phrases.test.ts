import { describe, expect, it } from "vitest";
import { daysText, hoursText, minutesText } from "./count-phrases.svelte";

describe("minutesText", () => {
  it.each([
    [0, "0 minutes"],
    [1, "1 minute"],
    [2, "2 minutes"],
    [59, "59 minutes"],
    [60, "1 hour"],
    [90, "90 minutes"],
    [120, "2 hours"],
    [1439, "1,439 minutes"],
    [1440, "1 day"],
    [1500, "25 hours"],
    [2880, "2 days"],
    [10080, "7 days"],
  ])("writes %i minutes as %s", (minutes, text) => {
    expect(minutesText(minutes)).toBe(text);
  });
});

describe("hoursText", () => {
  it.each([
    [0, "0 hours"],
    [1, "1 hour"],
    [2, "2 hours"],
    [1.5, "1.5 hours"],
    [24, "24 hours"],
    [48, "48 hours"],
  ])("writes %d hours as %s", (hours, text) => {
    expect(hoursText(hours)).toBe(text);
  });
});

describe("daysText", () => {
  it.each([
    [0, "0 days"],
    [1, "1 day"],
    [2, "2 days"],
    [30, "30 days"],
  ])("writes %i days as %s", (days, text) => {
    expect(daysText(days)).toBe(text);
  });
});
