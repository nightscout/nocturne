import { parseErrorBody } from "#lib/api/error-body.js";
import { errorCode, errorStatus } from "#lib/forms/submit-error.js";

/**
 * The code of the API's answer that no face has the clock's id. A 404 without it comes from
 * something between the screen and the API (a proxy while it restarts, a host that names no
 * tenant), and is a failed poll like any other.
 */
export const FACE_NOT_FOUND_CODE = "clock_face_not_found";

/**
 * How long the API must answer that the face does not exist, with no read of the face succeeding in
 * between, before the clock shows that it cannot be found. One answer does not end a clock that may
 * be sounding an alarm.
 */
export const MISSING_AFTER_MS = 60_000;

/** How often a clock that cannot be found asks for its face again. */
export const MISSING_POLL_INTERVAL_MS = 60_000;

/**
 * Whether `err` is the API's {@link FACE_NOT_FOUND_CODE} answer. The client throws the body it
 * parsed for a 404 the endpoint declares, a remote query throws its `HttpError`, and a 404 the
 * client did not parse leaves the body as text, so the code is read as the generated remote
 * functions read it.
 */
export function isFaceNotFound(err: unknown): boolean {
  if (errorStatus(err) !== 404) return false;
  return (errorCode(err) ?? parseErrorBody(err)?.code) === FACE_NOT_FOUND_CODE;
}
