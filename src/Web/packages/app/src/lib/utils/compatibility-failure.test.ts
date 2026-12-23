import { describe, expect, it } from "vitest";
import { ForwardingFailure } from "#lib/api/index.js";
import {
  comparisonFailedText,
  compatibilityProblemMessages,
  forwardingFailureText,
  nocturneRequestFailedText,
} from "./compatibility-failure.svelte";

describe("compatibility failure copy", () => {
  it.each(Object.values(ForwardingFailure).filter((r) => r !== ForwardingFailure.Failed))(
    "has its own sentence for %s",
    (reason) => {
      expect(forwardingFailureText(reason).length).toBeGreaterThan(10);
      expect(forwardingFailureText(reason)).not.toBe(forwardingFailureText(null));
    }
  );

  it.each([null, undefined, "", "NotAReason", "Could not connect to mongodb://owner:hunter2@db"])(
    "falls back to the generic line for %j",
    (reason) => {
      expect(forwardingFailureText(reason)).toBe(forwardingFailureText(ForwardingFailure.Failed));
      expect(forwardingFailureText(reason)).not.toContain("hunter2");
    }
  );

  it("has fixed lines for a failed Nocturne request and a failed comparison", () => {
    expect(nocturneRequestFailedText().length).toBeGreaterThan(10);
    expect(comparisonFailedText().length).toBeGreaterThan(10);
  });
});

describe("compatibility problem copy", () => {
  it("words each code a refused manual test carries", () => {
    expect(compatibilityProblemMessages()).toEqual({
      compatibility_url_missing: forwardingFailureText(ForwardingFailure.NotConfigured),
      compatibility_path_missing: "Enter the path to test.",
    });
  });
});
