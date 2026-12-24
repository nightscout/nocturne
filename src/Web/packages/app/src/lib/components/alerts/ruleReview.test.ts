import { describe, expect, it } from "vitest";
import type { AlertRuleResponse } from "@nocturne/api-client";
import { reviewAllowsUnchangedSave, ruleReviewMessage } from "./ruleReview";

type ReviewedRule = Pick<AlertRuleResponse, "reviewReasons" | "conditionIssues">;

const missing = { path: "threshold", reason: "field_missing", field: "value" };
const oldFormat = { path: "threshold", reason: "unsupported_schema", field: "schema_version" };

describe("ruleReviewMessage", () => {
  it("is null without a rule, and for a rule with nothing to review", () => {
    expect(ruleReviewMessage(undefined, true)).toBeNull();
    expect(ruleReviewMessage({}, true)).toBeNull();
    expect(ruleReviewMessage({ conditionIssues: [] }, true)).toBeNull();
  });

  it("gives the review reason first, then the condition issues", () => {
    expect(
      ruleReviewMessage(
        { reviewReasons: ["condition_type_unrecognized"], conditionIssues: [missing] },
        false
      )
    ).toBe(
      "Nocturne does not know the condition type of this rule, so the rule does not run. A condition is missing a setting it needs."
    );
  });
});

describe("reviewAllowsUnchangedSave", () => {
  it.each<[string, ReviewedRule, boolean]>([
    ["nothing to review", {}, false],
    ["a reason to check", { reviewReasons: ["severity_unrecognized"] }, true],
    ["a condition type to replace", { reviewReasons: ["condition_type_unrecognized"] }, false],
    ["a threshold to correct", { reviewReasons: ["legacy_threshold_implausible"] }, false],
    ["a reason this version does not know", { reviewReasons: ["new_reason"] }, false],
    [
      "two reasons to check",
      { reviewReasons: ["severity_unrecognized", "condition_duration_rounded"] },
      true,
    ],
    [
      "a reason to check and a threshold to correct",
      { reviewReasons: ["severity_unrecognized", "legacy_threshold_implausible"] },
      false,
    ],
    ["an old format", { conditionIssues: [oldFormat] }, false],
    [
      "a reason to check and an old format",
      { reviewReasons: ["severity_unrecognized"], conditionIssues: [oldFormat] },
      false,
    ],
    ["a condition to repair", { conditionIssues: [missing] }, false],
    [
      "a reason to check and a condition to repair",
      { reviewReasons: ["severity_unrecognized"], conditionIssues: [missing] },
      false,
    ],
  ])("for %s", (_, rule, allowed) => {
    expect(reviewAllowsUnchangedSave(rule)).toBe(allowed);
  });

  it("is false without a rule", () => {
    expect(reviewAllowsUnchangedSave(undefined)).toBe(false);
  });
});
