/**
 * Turns a failed passkey ceremony into something a person can act on.
 *
 * The browser's own messages leak through otherwise: a cancelled or timed-out prompt surfaces the
 * raw `NotAllowedError` text, and an empty options blob surfaces "Unexpected end of JSON input".
 * Callers pass the error here and log the original to the console.
 */

import { describeSubmitError, type ProblemCodeMessages } from "#lib/forms/submit-error.js";
import {
  alreadyRegistered,
  blocked,
  cancelled,
  cannotBeUsed,
  closedEarly,
  optionsFailed,
  stepFailed,
  unsupported,
} from "./passkey-messages.svelte.js";

/** Raised when the server didn't return a usable options blob. */
export class CeremonyOptionsError extends Error {
  constructor(message: string) {
    super(message);
    this.name = "CeremonyOptionsError";
  }
}

/**
 * Parses the WebAuthn options the server issued for a ceremony.
 *
 * @throws {CeremonyOptionsError} when the blob is missing, blank or not JSON.
 */
export function parseCeremonyOptions<T = Record<string, unknown>>(
  raw: string | null | undefined
): T {
  if (!raw || raw.trim() === "") {
    throw new CeremonyOptionsError("The server returned no passkey options");
  }

  let parsed: unknown;
  try {
    parsed = JSON.parse(raw);
  } catch {
    throw new CeremonyOptionsError("The passkey options could not be read");
  }

  if (typeof parsed !== "object" || parsed === null) {
    throw new CeremonyOptionsError("The passkey options were not an object");
  }

  // The options are the WebAuthn JSON the API relays from its FIDO library and
  // the browser validates in the ceremony itself; checking only that an object
  // arrived is deliberate, so its shape is asserted here and nowhere else.
  // eslint-disable-next-line @typescript-eslint/consistent-type-assertions -- see above
  return parsed as T;
}

/** Which ceremony failed — the wording differs between the two. */
export type PasskeyCeremony = "login" | "register";

/**
 * @param err The thrown value.
 * @param ceremony Whether the user was signing in or creating a passkey.
 * @param fallback Shown when nothing more specific applies.
 * @param codes The sentences the caller has for the server's problem codes.
 */
export function describePasskeyError(
  err: unknown,
  ceremony: PasskeyCeremony,
  fallback = stepFailed(),
  codes?: ProblemCodeMessages
): string {
  if (err instanceof CeremonyOptionsError) return optionsFailed();

  if (err && typeof err === "object" && "name" in err) {
    const { name } = err;
    switch (name) {
      // Cancelled, dismissed, or timed out — indistinguishable by design, so
      // the platform doesn't reveal whether a credential exists.
      case "NotAllowedError":
        return cancelled()[ceremony];
      case "InvalidStateError":
        return ceremony === "register" ? alreadyRegistered() : cannotBeUsed();
      case "AbortError":
        return closedEarly();
      case "SecurityError":
        return blocked();
      case "NotSupportedError":
      case "ConstraintError":
        return unsupported();
    }
  }

  // Errors from our own server: a 4xx message is written for the user.
  return describeSubmitError(err, fallback, codes);
}
