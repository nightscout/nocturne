import { describe, it, expect } from "vitest";
import { reviewReasonMessage } from "./reviewReason.svelte";

describe("reviewReasonMessage", () => {
  it("says nothing about a rule no update changed", () => {
    expect(reviewReasonMessage(undefined, true)).toBeNull();
    expect(reviewReasonMessage(null, true)).toBeNull();
  });

  it("explains a converted pre-redesign rule", () => {
    expect(reviewReasonMessage("legacy_condition_converted", true)).toBe(
      "This rule is from before the alerts redesign, and Nocturne converted it. Nocturne could not carry over its confirmation readings and hysteresis, so it alerts on the first reading that meets its condition. Check its conditions and save it."
    );
  });

  it("asks for a converted threshold below 40 mg/dL to be checked", () => {
    expect(reviewReasonMessage("legacy_threshold_implausible", true)).toContain(
      "is below 40 mg/dL"
    );
  });

  it("says a rule with an unknown condition type does not run, whether an update turned it off or not", () => {
    expect(reviewReasonMessage("condition_type_unrecognized", true)).toBe(
      "Nocturne does not know the condition type of this rule, so the rule does not run. Edit its conditions and save it."
    );
  });

  it("says a rule with an unknown severity shows it as critical, whether an update stored critical or not", () => {
    expect(reviewReasonMessage("severity_unrecognized", true)).toBe(
      "Nocturne does not know the severity of this rule, so the rule shows it as critical. Check its severity and save it."
    );
  });

  it("asks for a site or sensor age rounded to a whole minute to be checked", () => {
    expect(reviewReasonMessage("condition_duration_rounded", true)).toBe(
      "An update rounded the site age or sensor age of this rule to a whole minute. Check the age and save the rule."
    );
  });

  it("still asks for a review for a reason it has no sentence for", () => {
    expect(reviewReasonMessage("constructor", true)).toBe(
      "This rule was changed by an update. Check it and save it."
    );
  });

  it.each([
    ["legacy_condition_converted", /alerts on the first reading that meets its condition\.$/],
    ["legacy_threshold_implausible", /confirmation readings and hysteresis either\.$/],
    ["condition_type_unrecognized", /so the rule does not run\.$/],
    ["condition_duration_rounded", /to a whole minute\.$/],
    ["severity_unrecognized", /shows it as critical\.$/],
    ["constructor", /^This rule was changed by an update\.$/],
  ])("ends %s at what is wrong for a reader who cannot change the rule", (reason, end) => {
    const wrong = reviewReasonMessage(reason, false);
    expect(wrong).toMatch(end);
    expect(reviewReasonMessage(reason, true)?.startsWith(`${wrong} `)).toBe(true);
  });
});
