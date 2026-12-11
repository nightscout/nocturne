import { error, redirect } from "@sveltejs/kit";

type SignInLocals = Pick<App.Locals, "isShareHost" | "signInAddress">;

/**
 * Answers a remote query whose caller is not signed in: a redirect to sign in
 * that returns to the page the query was called from. A query reaches it as
 * `locals.answerUnauthorizedQuery`.
 *
 * A public share viewer has no account to sign into, and a share's dashboard
 * calls queries for categories the tenant may not share, so on a share host the
 * query fails with a plain 401 and only its widget shows the failure. A command
 * or form cannot redirect; it throws `error(401)` and the browser sends the
 * person to sign in (`createRemoteSignInFetch` in
 * `#lib/api/auth-interceptor`).
 */
export function answerUnauthorizedQuery(locals: SignInLocals): never {
  if (locals.isShareHost) error(401, "Unauthorized");
  redirect(302, locals.signInAddress());
}
