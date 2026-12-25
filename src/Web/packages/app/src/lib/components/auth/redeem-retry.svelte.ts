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

/** {@link redeemRetryMessage} for the read of a link that a page opened, or null with no failure. */
export function linkRetryMessage(err: unknown): string | null {
  if (!err) return null;
  return redeemRetryMessage(err, "Nocturne could not check the link. Wait a minute and try again.");
}

/** {@link linkRetryMessage} for an invite. */
export function inviteRetryMessage(err: unknown): string | null {
  if (!err) return null;
  return redeemRetryMessage(
    err,
    "Nocturne could not check the invite link. Wait a minute and try again."
  );
}

/** {@link redeemRetryMessage} for the lookup of a device code. */
export function deviceCodeRetryMessage(err: unknown): string | null {
  return redeemRetryMessage(err, "Nocturne could not check the code. Wait a minute and try again.");
}

/** {@link redeemRetryMessage} for the approval or the denial of a device. */
export function deviceAnswerRetryMessage(err: unknown): string | null {
  return redeemRetryMessage(
    err,
    "Nocturne could not save your answer. Wait a minute and try again."
  );
}
