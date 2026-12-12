import type { RequestEvent } from "@sveltejs/kit";
import { applyGrant } from "#lib/server/resolve-permissions.js";
import { isApiOutage } from "#lib/server/api-outage.js";
import { createServerApiClient } from "#lib/server/api-client-factory.js";
import { AUTH_COOKIE_NAMES } from "#lib/config/auth-cookies.js";
import { getEffectiveHost, getOriginalProto } from "#lib/server/request-host.js";

type GuestEvent = Pick<RequestEvent, "request" | "cookies" | "locals">;

const GUEST_LINK_MARKER_GRACE_MS = 30 * 24 * 60 * 60 * 1000;

/**
 * Signs the request in as a guest when the API accepts its guest-session cookie, and otherwise says
 * whether a guest link this browser held has ended (`locals.guestLinkExpired`). The API's guest
 * cookie expires with its session and is deleted when refused, so the guest link marker is what
 * still knows. An outage proves nothing about the link, so it never sets the flag.
 */
export async function authenticateGuestSession(
  event: GuestEvent,
  apiBaseUrl: string,
  fetchFn: typeof fetch
): Promise<void> {
  await readGuestSession(event, apiBaseUrl, fetchFn);
  const { locals, cookies } = event;
  locals.guestLinkExpired =
    !locals.isGuestSession &&
    !locals.sessionUnreadable &&
    cookies.get(AUTH_COOKIE_NAMES.guestLinkMarker) !== undefined;
}

/**
 * Asks with the guest cookie alone: with the instance key attached, a cookie the API cannot read
 * would authenticate as the instance service instead, and every visitor would render as a signed-in
 * guest.
 */
async function readGuestSession(
  event: GuestEvent,
  apiBaseUrl: string,
  fetchFn: typeof fetch
): Promise<void> {
  const guestSessionToken = event.cookies.get(AUTH_COOKIE_NAMES.guestSession);
  if (!guestSessionToken) return;

  const extraHeaders: Record<string, string> = {
    "X-Forwarded-Proto": getOriginalProto(event.request),
  };
  const forwardedHost = getEffectiveHost(event.request, event.cookies);
  if (forwardedHost) extraHeaders["X-Forwarded-Host"] = forwardedHost;

  try {
    const session = await createServerApiClient(apiBaseUrl, fetchFn, {
      guestSessionToken,
      extraHeaders,
    }).oidc.getSession();

    if (session?.isAuthenticated) {
      event.locals.user = {
        subjectId: session.subjectId ?? "guest",
        name: "Guest",
        email: undefined,
        roles: [],
        permissions: session.permissions ?? [],
        expiresAt: session.expiresAt,
      };
      event.locals.isAuthenticated = true;
      event.locals.isGuestSession = true;
      event.locals.guestExpiresAt = session.expiresAt;
      applyGrant(event.locals, session.grant);
      markGuestLink(event, session.expiresAt);
    }
  } catch (error) {
    console.error("Failed to validate guest session:", error);
    if (isApiOutage(error)) event.locals.sessionUnreadable = true;
  }
}

/**
 * Rewritten only when the session's expiry changes, so a guest's every response carries no cookie.
 * A session with no expiry is not marked: the marker's own end is counted from it.
 */
function markGuestLink({ cookies }: GuestEvent, expiresAt: string | undefined): void {
  const end = expiresAt === undefined ? Number.NaN : Date.parse(expiresAt);
  if (Number.isNaN(end)) return;
  const value = new Date(end).toISOString();
  if (cookies.get(AUTH_COOKIE_NAMES.guestLinkMarker) === value) return;
  cookies.set(AUTH_COOKIE_NAMES.guestLinkMarker, value, {
    path: "/",
    httpOnly: true,
    sameSite: "lax",
    expires: new Date(end + GUEST_LINK_MARKER_GRACE_MS),
  });
}
