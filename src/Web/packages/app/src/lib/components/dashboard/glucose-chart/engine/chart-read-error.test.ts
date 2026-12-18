import { error } from "@sveltejs/kit";
import { describe, expect, it } from "vitest";
import { chartReadError, chartReadFailed } from "./chart-read-error.svelte.js";

describe("the message of a failed chart read", () => {
  it("is the API's own sentence for a refusal that carries one", () => {
    const detail = "Date range must not exceed 366 days.";
    let refused: unknown;
    try {
      error(400, detail);
    } catch (e) {
      refused = e;
    }
    expect(chartReadError(refused)).toBe(detail);
  });

  it("is the fixed sentence for an error with no body", () => {
    expect(chartReadError(new Error("socket hang up"))).toBe(chartReadFailed());
    expect(chartReadFailed()).toBe("The chart data could not be loaded.");
  });
});
