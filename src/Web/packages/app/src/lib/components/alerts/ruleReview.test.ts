import { describe, expect, it } from "vitest";
import type { AlertRuleResponse } from "@nocturne/api-client";
import {
  partIsChanged,
  partIsSetAgain,
  partsToChange,
  partValues,
  reviewAllowsUnchangedSave,
  ruleReviewMessage,
  type RulePart,
} from "./ruleReview";
import { parseRule } from "./types";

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

describe("partsToChange", () => {
  const inScope = (scope: string, reason: string) => ({ path: scope, scope, reason });

  it.each<[string, ReviewedRule, RulePart[]]>([
    ["nothing to review", {}, []],
    ["a reason to check", { reviewReasons: ["severity_unrecognized"] }, []],
    [
      "an unknown condition type",
      { reviewReasons: ["condition_type_unrecognized"] },
      ["conditions"],
    ],
    [
      "a threshold that is not plausible",
      { reviewReasons: ["legacy_threshold_implausible"] },
      ["threshold"],
    ],
    [
      "conditions in an old format",
      { conditionIssues: [inScope("condition", "unsupported_schema")] },
      ["conditions"],
    ],
    [
      "auto-resolve in an old format",
      { conditionIssues: [inScope("auto_resolve", "unsupported_schema")] },
      ["auto_resolve"],
    ],
    [
      "smart snooze in an old format",
      { conditionIssues: [inScope("snooze", "unsupported_schema")] },
      ["snooze"],
    ],
    [
      "a setting the editor fills in",
      { conditionIssues: [inScope("condition", "field_missing")] },
      ["conditions"],
    ],
    ["a deleted rule", { conditionIssues: [inScope("condition", "not_found")] }, []],
    ["repeat settings", { conditionIssues: [inScope("renotify", "out_of_range")] }, []],
    [
      "two parts, each named once",
      {
        reviewReasons: ["condition_type_unrecognized"],
        conditionIssues: [
          inScope("condition", "field_missing"),
          inScope("snooze", "unsupported_schema"),
        ],
      },
      ["conditions", "snooze"],
    ],
  ])("for %s", (_, rule, parts) => {
    expect(partsToChange(rule)).toEqual(parts);
  });

  it("is empty without a rule", () => {
    expect(partsToChange(undefined)).toEqual([]);
  });
});

describe("partIsChanged", () => {
  const low = (value: number) => ({ type: "threshold", threshold: { operator: "<", value } });
  const composite = (...conditions: unknown[]) =>
    partValues(
      parseRule({
        conditionType: "composite",
        conditionParams: { operator: "or", conditions },
      } as unknown as AlertRuleResponse)
    );

  it("needs every threshold to be plausible", () => {
    const loaded = composite(low(5), low(300));
    const changedTo = (...values: number[]) =>
      partIsChanged("threshold", loaded, composite(...values.map(low)));
    expect(changedTo(5, 300, 70)).toBe(false);
    expect(changedTo(5, 200)).toBe(false);
    expect(changedTo(6, 300)).toBe(false);
    expect(changedTo(39, 300)).toBe(false);
    expect(changedTo(40, 300)).toBe(true);
    expect(changedTo(300)).toBe(true);
  });

  it("takes a target as a limit, and a missing limit as not plausible", () => {
    const target = {
      type: "threshold",
      threshold: { operator: "<", value_from: { fact: "target_low" } },
    };
    const missing = { type: "threshold", threshold: { operator: "<" } };
    expect(partIsChanged("threshold", composite(low(5)), composite(target))).toBe(true);
    expect(partIsChanged("threshold", composite(low(5)), composite(missing))).toBe(false);
  });

  it("finds a threshold inside a group, a not and a wait", () => {
    const wrapped = (value: number) =>
      composite({
        type: "not",
        not: { child: { type: "sustained", sustained: { minutes: 5, child: low(value) } } },
      });
    expect(partIsChanged("threshold", wrapped(5), wrapped(5))).toBe(false);
    expect(partIsChanged("threshold", wrapped(5), wrapped(70))).toBe(true);
  });

  it("takes any edit of the conditions when they hold no threshold", () => {
    const cob = (value: number) => composite({ type: "cob", cob: { operator: ">", value } });
    expect(partIsChanged("threshold", cob(1), cob(1))).toBe(false);
    expect(partIsChanged("threshold", cob(1), cob(2))).toBe(true);
  });

  it("allows a save with auto-resolve off, but not as its conditions set again", () => {
    const rule = (autoResolveEnabled: boolean, value = 90) =>
      partValues(
        parseRule({
          conditionType: "threshold",
          conditionParams: { operator: "<", value: 70 },
          autoResolveEnabled,
          autoResolveParams: low(value),
        } as unknown as AlertRuleResponse)
      );
    expect(partIsChanged("auto_resolve", rule(true), rule(false))).toBe(true);
    expect(partIsSetAgain("auto_resolve", rule(true), rule(false))).toBe(false);
    expect(partIsSetAgain("auto_resolve", rule(true), rule(true, 95))).toBe(true);
    expect(partIsChanged("conditions", rule(true), rule(false))).toBe(false);
  });
});
