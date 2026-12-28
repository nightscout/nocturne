import { scopeLabels } from "#lib/constants/scope-labels.svelte.js";
import { errorScopes, type ProblemCodeMessages } from "#lib/forms/submit-error.js";

/** The sentences for the problem codes a rule save is refused with. `err` names the missing scope. */
export function ruleRefusalCodes(err: unknown): ProblemCodeMessages {
  const labels: Record<string, string | undefined> = scopeLabels();
  const scope = errorScopes(err)?.[0];
  // Full access is the answer for conditions that Nocturne does not know, and no label to ask for.
  const label = scope === undefined || scope === "*" ? undefined : labels[scope];
  return {
    rule_data_unreadable: label
      ? `This alert uses data that your access does not include. To save it, you need the permission “${label}”.`
      : "This alert uses data that your access does not include.",
  };
}
