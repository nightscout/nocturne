/** Fallback shown when a submission fails for a reason we can't safely surface. */
export function genericSubmitError(): string {
  return "We could not save your changes. Try again.";
}

/** For a form whose follow-up step, after the record itself saved, threw. */
export function followUpError(): string {
  return "Your changes were saved, but the step after saving did not finish. Try again.";
}

/** Shown when a rate limiter turned the attempt away, so the credential is unspent. */
export function rateLimitedError(): string {
  return "Too many attempts. Wait a few minutes and try again.";
}

/** Shown when the thing an action referred to is no longer on the server. */
export function missingItemError(): string {
  return "That item no longer exists. Refresh the page to see what is there now.";
}

/**
 * Shown when the server refused an action because the session started from a sign-in link someone
 * else issued, and only the person's own sign-in may do it.
 */
export function signInRequiredError(): string {
  return "Sign in again to do this. This session started from a sign-in link.";
}

/**
 * Shown when the browser's guest link opens nothing: it has ended, or the access of the member who made it is
 * paused, which a guest is not told. A guest has no account, so no sign-in is offered.
 */
export function guestLinkExpiredError(): string {
  return "This guest link does not work now. It can be expired. Ask the person who shared it for a new link.";
}

/** Shown when a live guest opens a page its guest link does not cover. */
export function guestLinkForbiddenError(): string {
  return "This guest link does not give access to this page.";
}

/** Shown when a completed sign-in ceremony did not give the person a session. */
export function signInFailedError(): string {
  return "Could not sign you in. Try again.";
}

/** Shown when the server refused an action because the caller's role lacks the scope it needs. */
export function missingScopeError(): string {
  return "You do not have permission to do this.";
}
