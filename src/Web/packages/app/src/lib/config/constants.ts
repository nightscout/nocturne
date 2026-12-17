/**
 * Hardcoded frontend constants.
 *
 * These values used to be environment variables but were moved here because they are internal
 * tuning / build-time identity, not per-deployment config. If a self-hoster ever has a legitimate
 * reason to change one, promote it back to env — but the default should be "live in source".
 */

// WebSocket bridge tuning (server.js + @nocturne/bridge)
export const WEBSOCKET_RECONNECT_ATTEMPTS = 5;
export const WEBSOCKET_RECONNECT_DELAY_MS = 1_000;
export const WEBSOCKET_MAX_RECONNECT_DELAY_MS = 30_000;
export const WEBSOCKET_PING_TIMEOUT_MS = 15_000;
export const WEBSOCKET_PING_INTERVAL_MS = 20_000;

// Auth cookie names. Only matters under cookie-domain collisions; revisit
// if anyone reports a conflict.
export const COOKIE_ACCESS_TOKEN_NAME = ".Nocturne.AccessToken";
export const COOKIE_REFRESH_TOKEN_NAME = ".Nocturne.RefreshToken";
// Platform-admin tenant-access grant (short-lived, tenant-pinned). Must be forwarded
// to the API alongside the session so out-of-tenant superuser requests carry it.
export const COOKIE_PLATFORM_ACCESS_NAME = ".Nocturne.PlatformAccess";
// Guest-link session, issued by the API. Set by the API (not this app), so the
// name is fixed by the server side.
export const COOKIE_GUEST_SESSION_NAME = "nocturne-guest-session";
// Written by this app beside a live guest session, and kept past the session's end: the API's
// guest cookie expires with the session, so only this tells an expired guest link from a visitor
// who never had one.
export const COOKIE_GUEST_LINK_MARKER_NAME = "nocturne-guest-link";
// Short-lived proof that a recovery code was spent, issued by the API. Carries no session:
// the API accepts it for passkey enrolment only, so it has to reach that ceremony and
// nothing about it makes the visitor signed in.
export const COOKIE_RECOVERY_SESSION_NAME = ".Nocturne.RecoverySession";
// Which method last completed a sign-in, written by the API next to the session cookies so it
// carries the same Domain. A functional preference, not a credential: it outlives sign-out on
// purpose, because a signed-out visitor is who it is for.
export const COOKIE_LAST_SIGN_IN_NAME = "LastSignIn";
// Step-up token the API hands across the OIDC callback redirect when the account also has an
// authenticator. The login page spends it once to open the authenticator step.
export const COOKIE_TOTP_STEP_UP_NAME = ".Nocturne.TotpStepUp";
// The token of a device its holder trusted at the authenticator step, issued by the API. Not a
// session: the API reads it only after a passkey or identity provider has accepted the same
// account, to decide whether to skip the code. It outlives sign-out on purpose.
export const COOKIE_TRUSTED_DEVICE_NAME = ".Nocturne.TrustedDevice";
// A provider identity the API offered to an existing account, waiting for that account's answer on
// this host. The API uses the prefixed name where its cookies are Secure, which only this host can
// set, and the plain one on an http deployment, where a browser refuses the prefix.
export const COOKIE_PENDING_IDENTITY_LINK_NAME = "__Host-Nocturne.PendingIdentityLink";
export const COOKIE_PENDING_IDENTITY_LINK_HTTP_NAME = ".Nocturne.PendingIdentityLink";

// OpenTelemetry service identity (build-time, not deployment config)
export const OTEL_SERVICE_NAME = "nocturne-web";
