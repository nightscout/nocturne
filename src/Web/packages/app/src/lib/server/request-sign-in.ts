import { redirect } from "@sveltejs/kit";
import { satisfiesAllScopes } from "#lib/authorization/scopes.js";
import { refuseExpiredGuestLink } from "#lib/navigation/guest-link-expired.js";
import { refuseGuestLink } from "#lib/navigation/guest-link-forbidden.js";
import { safeReturnUrl } from "#lib/navigation/safe-return-url.js";
import { SHOWN_ADDRESS_HEADER, signInAddress } from "#lib/navigation/sign-in-address.js";
import { getOriginalHost, getOriginalProto } from "#lib/server/request-host.js";

type PageRequest = {
  url: Pick<URL, "pathname" | "search">;
  request: Request;
  isRemoteRequest: boolean;
  isDataRequest: boolean;
};

/**
 * The origin the browser addressed, as the edge reports it. `request.url` is the address the
 * gateway forwarded to, which differs from the browser's under a rewritten Host.
 */
function edgeOrigin(request: Request): string | undefined {
  const host = getOriginalHost(request);
  if (host === null) return undefined;
  const origin = `${getOriginalProto(request)}://${host}`;
  return URL.canParse(origin) ? new URL(origin).origin : undefined;
}

/**
 * The page a request belongs to, as a path with its query, or undefined when that is not known.
 *
 * `event.url` is the page for everything but a query the browser calls: SvelteKit has already
 * removed a data request's suffix and reserved parameters from it, and a command or form sends the
 * page in `x-sveltekit-pathname`. A data request names the shown address in a header where that is
 * another one. A browser-called query sends no page header, so its `event.url` is the remote
 * endpoint; the page is the Referer, which the browser sets to the address of the document that
 * made the call. A Referer from another origin is never the page.
 */
export function requestPage({
  url,
  request,
  isRemoteRequest,
  isDataRequest,
}: PageRequest): string | undefined {
  const shown = isDataRequest && safeReturnUrl(request.headers.get(SHOWN_ADDRESS_HEADER), "");
  if (shown) return shown;

  const browserQuery = isRemoteRequest && request.headers.get("x-sveltekit-pathname") === null;
  if (!browserQuery) return url.pathname + url.search;

  const referer = request.headers.get("referer");
  if (referer === null || !URL.canParse(referer)) return undefined;

  const page = new URL(referer);
  if (page.origin !== edgeOrigin(request)) return undefined;
  return page.pathname + page.search;
}

/**
 * The sign-in address that returns to the page the request belongs to, or the bare sign-in address
 * where the page is not known. A query cannot read `event.url` (SvelteKit throws), so a remote
 * function takes the address from `locals.signInAddress`, which closes over the hook's own event.
 */
export function signInAddressForRequest(event: PageRequest): string {
  return signInAddress(requestPage(event));
}

type GuardLocals = Pick<
  App.Locals,
  | "isAuthenticated"
  | "user"
  | "isGuestSession"
  | "effectivePermissions"
  | "guestLinkExpired"
  | "signInAddress"
>;

/**
 * The guard of a page only a signed-in person may open: a signed-out visitor goes to sign in and
 * comes back to the page. A browser whose guest link has ended has no account to sign into, so it
 * gets the link-expired refusal instead. A live guest opens the section only when its grant covers
 * every scope in `guestScopes`, and is refused otherwise, never sent to sign in.
 */
export function requireSignedIn(locals: GuardLocals, guestScopes: readonly string[] | null): void {
  if (locals.isAuthenticated && locals.user) {
    if (!locals.isGuestSession) return;
    if (guestScopes && satisfiesAllScopes(locals.effectivePermissions ?? [], guestScopes)) return;
    refuseGuestLink();
  }
  if (locals.guestLinkExpired) refuseExpiredGuestLink();
  redirect(303, locals.signInAddress());
}
