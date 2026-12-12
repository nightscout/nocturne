import { error, redirect } from "@sveltejs/kit";
import { refuseExpiredGuestLink } from "#lib/navigation/guest-link-expired.js";

type SignInLocals = Pick<
  App.Locals,
  "isShareHost" | "isGuestSession" | "signInAddress" | "guestLinkExpired"
>;

/**
 * Answers a remote query whose caller is not signed in: a redirect to sign in that returns to the
 * page the query was called from. A query reaches it as `locals.answerUnauthorizedQuery`.
 *
 * A public share viewer has no account to sign into, and a share's dashboard calls queries for
 * categories the tenant may not share, so on a share host the query fails with a plain 401 and only
 * its widget shows the failure. A live guest has no account to sign into either, and its grant may
 * not cover a query the page makes, so it gets the same plain 401. A browser whose guest link has
 * ended gets the link-expired refusal.
 */
export function answerUnauthorizedQuery(locals: SignInLocals): never {
  if (locals.isShareHost || locals.isGuestSession) error(401, "Unauthorized");
  if (locals.guestLinkExpired) refuseExpiredGuestLink();
  redirect(302, locals.signInAddress());
}

/**
 * Answers a remote command or form whose caller is not signed in. A command cannot redirect, so it
 * throws `error(401)` and the browser sends the person to sign in (`createRemoteSignInFetch` in
 * `#lib/api/auth-interceptor`), except a browser whose guest link has ended, which gets the
 * link-expired refusal the browser leaves on the page. A command or form reaches it as
 * `locals.answerUnauthorizedCommand`.
 */
export function answerUnauthorizedCommand(locals: Pick<SignInLocals, "guestLinkExpired">): never {
  if (locals.guestLinkExpired) refuseExpiredGuestLink();
  error(401, "Unauthorized");
}
