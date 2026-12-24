import type { AlertRuleResponse, AlertRuleSettingOptionsResponse } from "@nocturne/api-client";
import { storedConditionIssuesMessage } from "./conditionIssues.svelte";
import { reasonsNeedOnlyACheck, reviewReasonsMessage } from "./reviewReason.svelte";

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
 * Whether the review asks only for a check and a save. A condition issue always needs an edit: for
 * an old format, the editor leaves out the parts it cannot read, and the server accepts the rest.
 */
export function reviewAllowsUnchangedSave(rule: ReviewedRule | undefined): boolean {
  const reasons = rule?.reviewReasons ?? [];
  return reasons.length > 0 && reasonsNeedOnlyACheck(reasons) && !rule?.conditionIssues?.length;
}
