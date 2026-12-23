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
 * The reasons for which the editor holds the rule as it is stored, so there is only something to
 * check.
 */
const REASONS_TO_CHECK = [
  "legacy_condition_converted",
  "condition_duration_rounded",
  "severity_unrecognized",
];

/**
 * Whether the review asks only for a check and a save. Any other reason needs an edit: the editor
 * can hold a stand-in, which a save would store, or a value that is not plausible. So does each
 * condition issue. For an old format, the editor leaves out the parts it cannot read, and the
 * server accepts the rest.
 */
export function reviewAllowsUnchangedSave(rule: ReviewedRule | undefined): boolean {
  const reasons = rule?.reviewReasons ?? [];
  return (
    reasons.length > 0 &&
    reasons.every((reason) => REASONS_TO_CHECK.includes(reason)) &&
    !rule?.conditionIssues?.length
  );
}
