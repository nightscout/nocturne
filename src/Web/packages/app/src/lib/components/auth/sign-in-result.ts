import type {
  PasskeyLoginCompleteResponse,
  SetupOwnerCompleteResponse,
} from "@nocturne/api-client";
import { signInFailedError } from "#lib/forms/submit-messages.svelte.js";
import { loginComplete } from "#lib/api/generated/passkeys.generated.remote.js";
import { setAuthCookies } from "#routes/(unauthenticated)/auth/auth.remote.js";
import type { AssertionSubmission } from "./passkey-login";

/**
 * Submits a passkey sign-in whose answer goes to {@link settleSignIn}, which hands any first
 * recovery codes to a caller that shows them.
 */
export function completePasskeySignIn(assertion: AssertionSubmission) {
  return loginComplete({ ...assertion, showsRecoveryCodes: true });
}

export type SignInOutcome =
  | { state: "refused"; message: string }
  /** The passkey was accepted but the account also has an authenticator, so no session exists yet. */
  | { state: "second-factor"; stepUpToken: string }
  /**
   * `recoveryCodes` holds the member's first codes when this sign-in issued them, and is empty
   * otherwise. The API shows them nowhere else, so they are shown before the caller moves on.
   * `hasSession` is false when only the codes are left to show: the browser holds no session, so a
   * caller whose next step needs one sends the person to sign in after the codes are saved.
   */
  | { state: "signed-in"; recoveryCodes: string[]; hasSession: boolean };

/** What a sign-in that issued a session may go on with: see {@link validateSession}. */
export type SessionCheck = "valid" | "codes-only" | "refused";

/**
 * Checks the session a sign-in issued. "valid" when there is no token to validate or the session
 * validates. "codes-only" when recovery codes were issued and the session does not validate or
 * validating it fails: the API shows the codes nowhere else, so they are shown all the same.
 * Without codes, a session that does not validate is "refused" and a failed validation rethrows.
 */
export async function validateSession(
  accessToken: string | null | undefined,
  recoveryCodes: readonly string[]
): Promise<SessionCheck> {
  if (!accessToken) return "valid";
  try {
    if ((await setAuthCookies()).success) return "valid";
  } catch (err) {
    if (recoveryCodes.length === 0) throw err;
  }
  return recoveryCodes.length > 0 ? "codes-only" : "refused";
}

/**
 * Turns a completed passkey ceremony into a session. A signed-in outcome has had its session
 * validated, unless it carries recovery codes: a session that does not validate, or a validation
 * that fails, then still shows the codes, since the API shows them nowhere else. Without codes, a
 * session that does not validate is refused. The page data is not refreshed here: the caller
 * refreshes it as it moves on, which waits while recovery codes are on screen, since a refresh
 * would carry a signed-in page away.
 */
export async function settleSignIn(
  result: PasskeyLoginCompleteResponse | SetupOwnerCompleteResponse
): Promise<SignInOutcome> {
  if (!result.success) return { state: "refused", message: signInFailedError() };

  if ("totpRequired" in result && result.totpRequired) {
    return result.stepUpToken
      ? { state: "second-factor", stepUpToken: result.stepUpToken }
      : { state: "refused", message: signInFailedError() };
  }

  const recoveryCodes = result.recoveryCodes ?? [];

  const session = await validateSession(result.accessToken, recoveryCodes);
  if (session === "refused") {
    return { state: "refused", message: signInFailedError() };
  }

  return { state: "signed-in", recoveryCodes, hasSession: session === "valid" };
}
