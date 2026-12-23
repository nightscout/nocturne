import type { AlertRuleResponse, AlertRuleSettingOptionsResponse } from "@nocturne/api-client";
import { storedConditionIssuesMessage } from "./conditionIssues.svelte";
import { reviewReasonsMessage } from "./reviewReason.svelte";

type ReviewedRule = Pick<AlertRuleResponse, "reviewReasons" | "conditionIssues">;

/** Why a stored rule needs a review or cannot run as set, or `null` when it does not and can. */
export function ruleReviewMessage(
  rule: ReviewedRule | undefined,
  canChange: boolean,
  options?: AlertRuleSettingOptionsResponse
): string | null {
  const sentences = [
    reviewReasonsMessage(rule?.reviewReasons, canChange),
    storedConditionIssuesMessage(rule?.conditionIssues, canChange, options),
  ].filter((m): m is string => m !== null);
  return sentences.length > 0 ? sentences.join(" ") : null;
}

/**
 * An unknown condition type has a stand-in in the editor, which a save would store. An implausible
 * threshold would be stored as it is, and its warning would be gone.
 */
const REASONS_THAT_NEED_AN_EDIT = ["condition_type_unrecognized", "legacy_threshold_implausible"];

/**
 * Whether the review asks only for a check and a save. A condition issue needs an edit, because the
 * server refuses it, except an old format, which a save rewrites.
 */
export function reviewAllowsUnchangedSave(rule: ReviewedRule | undefined): boolean {
  const issues = rule?.conditionIssues ?? [];
  return (
    (!!rule?.reviewReasons?.length || issues.length > 0) &&
    !rule?.reviewReasons?.some((reason) => REASONS_THAT_NEED_AN_EDIT.includes(reason)) &&
    issues.every((issue) => issue.reason === "unsupported_schema")
  );
}
