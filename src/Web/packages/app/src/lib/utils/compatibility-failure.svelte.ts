import { ForwardingFailure } from "#lib/api/index.js";
import type { ProblemCodeMessages } from "#lib/forms/submit-error.js";

const forwardingMessages: Record<ForwardingFailure, string> = {
  [ForwardingFailure.Failed]:
    "The request to Nightscout failed. Check the Nightscout URL and try again.",
  [ForwardingFailure.NotConfigured]: "No Nightscout URL is set. Enter the URL.",
  [ForwardingFailure.InvalidUrl]: "The Nightscout URL must start with http:// or https://.",
  [ForwardingFailure.CredentialRoute]:
    "This path holds a Nocturne credential. Nocturne never sends it to another host.",
  [ForwardingFailure.OutsideBase]: "The path must stay under the Nightscout URL.",
  [ForwardingFailure.TimedOut]: "Nightscout did not answer in time. Try again later.",
};

const forwardingMessageByName: ReadonlyMap<string, string> = new Map(
  Object.entries(forwardingMessages)
);

/**
 * The sentence for a request to Nightscout that got no answer, or the generic line for none or an
 * unknown reason.
 */
export function forwardingFailureText(reason: ForwardingFailure | string | null | undefined) {
  return (
    (reason ? forwardingMessageByName.get(reason) : undefined) ??
    forwardingMessages[ForwardingFailure.Failed]
  );
}

/** The sentence for each problem code a refused manual test carries. */
export function compatibilityProblemMessages(): ProblemCodeMessages {
  return {
    compatibility_url_missing: forwardingMessages[ForwardingFailure.NotConfigured],
    compatibility_path_missing: "Enter the path to test.",
  };
}

export function nocturneRequestFailedText() {
  return "The request to Nocturne failed. Try again.";
}

export function comparisonFailedText() {
  return "The comparison failed.";
}
