import { isWorthRetrying } from "#lib/api/api-outage.js";
import { describeSubmitError, errorStatus } from "#lib/forms/submit-error.js";

/**
 * What to tell a person whose code or link got no answer, or null when the API refused it. A rate
 * limit names the one-minute window of the redeem endpoints, because a login code lives only
 * minutes.
 */
export function redeemRetryMessage(err: unknown, outage: string): string | null {
  if (!isWorthRetrying(err)) return null;
  if (errorStatus(err) === 429) return "Too many attempts. Wait a minute and try again.";
  return describeSubmitError(err, outage);
}
