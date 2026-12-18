import { describe, expect, it } from "vitest";
import { describeError } from "./errors";

const UNREACHABLE = "Could not reach the site. Check the connection.";

describe("describeError", () => {
  it("says the site could not be reached when the network failed", () => {
    expect(describeError(new TypeError("Failed to fetch"))).toBe(UNREACHABLE);
  });

  it("says the same when the deadline passed, not the browser's own text", () => {
    expect(describeError(new DOMException("signal timed out", "TimeoutError"))).toBe(UNREACHABLE);
  });

  it("keeps the message of any other abort", () => {
    expect(describeError(new DOMException("The user aborted a request.", "AbortError"))).toBe(
      "The user aborted a request.",
    );
  });
});
