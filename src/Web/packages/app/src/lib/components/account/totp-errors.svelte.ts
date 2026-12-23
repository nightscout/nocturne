/**
 * Turns a refused authenticator setup into something a person can act on.
 *
 * The server names the check that refused — `TotpSetupFailure` — and never the wording, so the copy
 * lives here. Both `setup` and `verify-setup` carry the value as the `detail` of their 400, which
 * the generated remote wrapper forwards as the thrown `HttpError`'s `body.message`.
 */

import { enumValue } from "#lib/components/ui/enum-value.js";
import { TotpSetupFailure } from "@nocturne/api-client";
import { describeSubmitError, errorMessage, errorStatus } from "#lib/forms/submit-error.js";

/** Exhaustive: a failure the server can raise must have copy here. */
const setupFailures = (): Record<TotpSetupFailure, string> => ({
  [TotpSetupFailure.InvalidCode]: "The code was not accepted. Type the current code from your app.",
  [TotpSetupFailure.ChallengeUnreadable]: 
    "This two-factor setup is no longer valid. Start it again from your security settings.",
  [TotpSetupFailure.ChallengeExpired]: 
    "This two-factor setup took too long. Start it again from your security settings.",
  [TotpSetupFailure.NoPrimaryFactor]:
    "Add a passkey or link a sign-in provider first. An authenticator app is a second step, not a way in on its own.",
  [TotpSetupFailure.SubjectNotFound]:
    "We couldn't load your account. Sign out and back in, then try again.",
});

function setupFailure(err: unknown): TotpSetupFailure | undefined {
  const body = errorMessage(err)?.trim();
  // Own keys only: `in` would also answer to "toString" and "constructor",
  // which resolve to functions rather than copy.
  return body !== undefined && Object.hasOwn(setupFailures(), body)
    ? enumValue(TotpSetupFailure, body)
    : undefined;
}

/** Shown when completing setup fails for a reason we can't name. */
export const totpSetupFallback = () => "Verification failed. Check the code and try again.";

/** Shown when starting setup fails for a reason we can't name. */
export const totpSetupStartFallback = () =>
  "We couldn't start authenticator setup. Please try again.";

/**
 * @param err The thrown value.
 * @param fallback Shown when nothing more specific applies.
 */
export function describeTotpSetupError(err: unknown, fallback = totpSetupFallback()): string {
  const failure = setupFailure(err);
  if (failure !== undefined) return setupFailures()[failure];

  // Every 400 from this endpoint is a failure code, so one this build doesn't
  // know is not copy — showing it verbatim, as describeSubmitError would, puts
  // an identifier in front of the user.
  if (errorStatus(err) === 400) return fallback;

  return describeSubmitError(err, fallback);
}

/**
 * The same map for the call that _starts_ enrolment, which refuses for its own reasons and so
 * carries its own fallback.
 *
 * @param err The thrown value.
 */
export function describeTotpSetupStartError(err: unknown): string {
  return describeTotpSetupError(err, totpSetupStartFallback());
}
