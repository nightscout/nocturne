import { errorStatus } from "#lib/forms/submit-error.js";

/**
 * Whether a failed API call says nothing about the caller: the API was unreachable, timed out or
 * answered 5xx. Any other status is the API's own verdict (no session, not permitted, gone).
 */
export function isApiOutage(error: unknown): boolean {
  const status = errorStatus(error);
  return status === undefined || status >= 500;
}

/**
 * Whether a failed attempt to redeem a code or link brought no verdict on it, so the same one is
 * worth another try: an outage, or a rate limiter that turned the attempt away. The code can still
 * be spent, when the API failed after it took the code or its answer was lost.
 */
export function isWorthRetrying(error: unknown): boolean {
  return isApiOutage(error) || errorStatus(error) === 429;
}
