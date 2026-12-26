import { resolve } from "$app/paths";
import { AlertsProblemCause, RelayHold, type AlertsProblem } from "#lib/api/index.js";
import { relayHoldText } from "#lib/components/alerts/relayText.svelte.js";

function causeText(cause: AlertsProblemCause | undefined): string {
  switch (cause) {
    case AlertsProblemCause.Stopped:
      return "The channel stopped.";
    case AlertsProblemCause.NoRecipient:
      return "The channel has no recipient.";
    case AlertsProblemCause.RelayNotConnected:
      return relayHoldText(RelayHold.NotConnected, undefined);
    case AlertsProblemCause.RelayKeyRefused:
      return relayHoldText(RelayHold.KeyRefused, undefined);
    case AlertsProblemCause.RelayNoPlanToken:
      return relayHoldText(RelayHold.NoPlanToken, undefined);
    case AlertsProblemCause.RelayPlanEnded:
      return relayHoldText(RelayHold.PlanEnded, undefined);
    case AlertsProblemCause.NoChannel:
      return "This alert has no channel.";
    case AlertsProblemCause.OnlyWhileOpen:
      return "This alert only shows while Nocturne is open.";
    case AlertsProblemCause.NotTested:
      return "Send a test alert to make sure that this alert arrives.";
    case AlertsProblemCause.NoAlertOn:
      return "No alert is on.";
    default:
      return "The channel does not send.";
  }
}

/** Why alerts are not known to reach someone, after the name of the alert rule when there is one. */
export function alertsProblemText(problem: AlertsProblem): string {
  const text = causeText(problem.cause);
  return problem.ruleName ? `${problem.ruleName}: ${text}` : text;
}

/** Where the problem is repaired: the page of the alert rule, or the setup page for a starter alert. */
export function alertsProblemHref(problem: AlertsProblem): string {
  return problem.ownRuleId
    ? resolve("/(authenticated)/alerts/[id]", { id: problem.ownRuleId })
    : resolve("/(unauthenticated)/setup/(guided)/[item]", { item: "alerts" });
}

export function alertsProblemLabel(problem: AlertsProblem): string {
  if (problem.notSent) return "Not sending";
  switch (problem.cause) {
    case AlertsProblemCause.NoAlertOn:
      return "Alerts are off";
    case AlertsProblemCause.OnlyWhileOpen:
      return "Only while open";
    default:
      return "Not tested";
  }
}
