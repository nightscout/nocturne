/**
 * Authentication Cookie Configuration
 *
 * Cookie names are hardcoded constants. They previously came from env so they could match the API's
 * Oidc:Cookie configuration, but in practice the API never overrode them — both sides just used the
 * defaults.
 */

import {
  COOKIE_ACCESS_TOKEN_NAME,
  COOKIE_REFRESH_TOKEN_NAME,
  COOKIE_PLATFORM_ACCESS_NAME,
  COOKIE_GUEST_SESSION_NAME,
  COOKIE_GUEST_LINK_MARKER_NAME,
  COOKIE_RECOVERY_SESSION_NAME,
  COOKIE_LAST_SIGN_IN_NAME,
  COOKIE_TOTP_STEP_UP_NAME,
  COOKIE_TRUSTED_DEVICE_NAME,
  COOKIE_PENDING_IDENTITY_LINK_NAME,
  COOKIE_PENDING_IDENTITY_LINK_HTTP_NAME,
} from "./constants";

export function getAccessTokenCookieName(): string {
  return COOKIE_ACCESS_TOKEN_NAME;
}

export function getRefreshTokenCookieName(): string {
  return COOKIE_REFRESH_TOKEN_NAME;
}

export const AUTH_COOKIE_NAMES = {
  accessToken: COOKIE_ACCESS_TOKEN_NAME,
  refreshToken: COOKIE_REFRESH_TOKEN_NAME,
  platformAccess: COOKIE_PLATFORM_ACCESS_NAME,
  guestSession: COOKIE_GUEST_SESSION_NAME,
  guestLinkMarker: COOKIE_GUEST_LINK_MARKER_NAME,
  recoverySession: COOKIE_RECOVERY_SESSION_NAME,
  isAuthenticated: "IsAuthenticated",
  lastSignIn: COOKIE_LAST_SIGN_IN_NAME,
  totpStepUp: COOKIE_TOTP_STEP_UP_NAME,
  trustedDevice: COOKIE_TRUSTED_DEVICE_NAME,
  pendingIdentityLink: COOKIE_PENDING_IDENTITY_LINK_NAME,
  pendingIdentityLinkHttp: COOKIE_PENDING_IDENTITY_LINK_HTTP_NAME,
} as const;

/** A cookie as the browser sent it, under the name it must reach the API by. */
export interface NamedCookie {
  name: string;
  value: string;
}

/**
 * The identity offer this browser holds, under whichever of its two names the API set. The plain
 * name is read over plain HTTP only: a browser lets another host of the domain set it, and refuses
 * that for the `__Host-` one.
 */
export function readPendingIdentityLink(
  cookies: { get(name: string): string | undefined },
  proto: string
): NamedCookie | undefined {
  const names: string[] = [AUTH_COOKIE_NAMES.pendingIdentityLink];
  if (proto === "http") names.push(AUTH_COOKIE_NAMES.pendingIdentityLinkHttp);
  for (const name of names) {
    const value = cookies.get(name);
    if (value) return { name, value };
  }
  return undefined;
}

/**
 * Every cookie that carries session identity. `authHandle` falls back to the guest cookie when both
 * token cookies are absent, so a logout that leaves the guest cookie (or a platform-access grant)
 * behind signs the visitor straight back in. The guest link marker is cleared with them, or a
 * person who signed out would be told their guest link expired.
 */
const SESSION_COOKIE_NAMES = [
  AUTH_COOKIE_NAMES.accessToken,
  AUTH_COOKIE_NAMES.refreshToken,
  AUTH_COOKIE_NAMES.isAuthenticated,
  AUTH_COOKIE_NAMES.guestSession,
  AUTH_COOKIE_NAMES.guestLinkMarker,
  AUTH_COOKIE_NAMES.platformAccess,
] as const;

/** Minimal shape of SvelteKit's `Cookies`, so this stays testable. */
export interface CookieDeleter {
  delete(name: string, opts: { path: string }): void;
}

/** Clears every session cookie. Used by both logout entry points. */
export function clearAuthCookies(cookies: CookieDeleter): void {
  for (const name of SESSION_COOKIE_NAMES) {
    cookies.delete(name, { path: "/" });
  }
}
