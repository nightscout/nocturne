import { describe, expect, it } from "vitest";
import { formatLifespan } from "./age.svelte";

describe("a tracker's lifespan", () => {
  it.each([
    [undefined, "Not set"],
    [1, "1 hour"],
    [23, "23 hours"],
    [24, "1 day"],
    [47, "1 day"],
    [48, "2 days"],
  ])("writes %s hours as %s", (hours, text) => {
    expect(formatLifespan(hours)).toBe(text);
  });
});
