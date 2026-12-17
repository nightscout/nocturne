import { AUTH_COOKIE_NAMES } from "../config/auth-cookies";

/**
 * Minimal subset of SvelteKit's Cookies interface we need for propagation. Kept narrow so this
 * module can be unit-tested without importing SvelteKit.
 */
export interface CookieSetter {
  set(name: string, value: string, opts: CookieSetOptions & { path: string }): void;
  delete(name: string, opts: { path: string; domain?: string; secure?: boolean }): void;
}

export interface CookieSetOptions {
  httpOnly?: boolean;
  secure?: boolean;
  sameSite?: "lax" | "strict" | "none" | boolean;
  maxAge?: number;
  expires?: Date;
  domain?: string;
}

const AUTH_COOKIE_SET: ReadonlySet<string> = new Set([
  AUTH_COOKIE_NAMES.accessToken,
  AUTH_COOKIE_NAMES.refreshToken,
  AUTH_COOKIE_NAMES.isAuthenticated,
  // Guest sessions are established by a server-side remote function, so the
  // API's Set-Cookie has to be forwarded or the visitor never gets a session.
  // Its deletions matter too: the API clears it once the grant is revoked or
  // expired, which stops the browser resending a dead cookie.
  AUTH_COOKIE_NAMES.guestSession,
  // Recovery-code sign-in is a server-side form, so the API's Set-Cookie has to be forwarded
  // or the recovery session never reaches the browser and the passkey the visitor came to
  // register cannot be enrolled. Its deletion matters too: the API spends the cookie once the
  // credential exists.
  AUTH_COOKIE_NAMES.recoverySession,
  // The passkey and authenticator sign-ins complete inside a remote function, so the API's
  // Set-Cookie for the last-used-method hint has to be forwarded or only the OIDC flow — which
  // is a browser redirect — would ever record one.
  AUTH_COOKIE_NAMES.lastSignIn,
  // The authenticator step is a server-side form, so the API's Set-Cookie for a newly trusted
  // device has to be forwarded or the device is listed as trusted and never recognised. Its
  // deletion matters too: the API clears it when the holder stops trusting this device.
  AUTH_COOKIE_NAMES.trustedDevice,
  // An identity offer is read and answered through this server, so the API's deletion of an
  // answered or ended one has to be forwarded or the browser keeps resending it.
  AUTH_COOKIE_NAMES.pendingIdentityLink,
  AUTH_COOKIE_NAMES.pendingIdentityLinkHttp,
]);

/**
 * Propagate auth-related Set-Cookie headers from a server-to-server fetch response onto the
 * outgoing SvelteKit response cookies, so the browser actually receives rotated tokens after an
 * internal session refresh.
 *
 * Without this, SSR-initiated calls (authHandle, remote functions, load functions) trigger token
 * rotation on the backend but the rotated cookies never make it back to the browser — causing the
 * next request to fail authentication and redirect to /auth/login.
 *
 * Only auth cookies are propagated; unrelated Set-Cookie headers from the backend are ignored.
 *
 * The API deliberately emits some cookies twice under one name: a host-scoped expiry alongside the
 * domain-wide value or expiry, so a browser holding a cookie from before the domain was widened
 * converges on the wide one, and so sign-out clears both. SvelteKit's cookie jar is keyed by name
 * alone and would keep only the last of such a pair — silently defeating both. `emitRaw` receives
 * the host-scoped half verbatim, for a caller to append to the response as its own Set-Cookie
 * header. Without it, only the domain-wide half survives, which is the older behaviour and no worse
 * than it was.
 */
export function propagateAuthCookies(
  setCookieHeaders: readonly string[],
  cookies: CookieSetter,
  emitRaw?: (header: string) => void
): void {
  for (const header of setCookieHeaders) {
    const parsed = parseSetCookieHeader(header);
    if (!parsed) continue;
    if (!AUTH_COOKIE_SET.has(parsed.name)) continue;

    // The pair is distinguished by the Domain attribute, so the host-scoped header is the half
    // routed to `emitRaw`.
    if (
      emitRaw &&
      parsed.domain === undefined &&
      hasDomainWideSibling(setCookieHeaders, parsed.name)
    ) {
      emitRaw(header);
      continue;
    }

    if (parsed.isDeletion) {
      cookies.delete(parsed.name, {
        path: parsed.path ?? "/",
        ...(parsed.domain !== undefined ? { domain: parsed.domain } : {}),
        // A browser ignores the expiry of a `__Host-` cookie that is not itself Secure.
        ...(parsed.secure !== undefined ? { secure: parsed.secure } : {}),
      });
      continue;
    }

    // httpOnly is always passed: SvelteKit's cookies.set defaults an omitted one to true, which
    // would hide the script-readable IsAuthenticated marker from the client auth guard.
    const opts: CookieSetOptions & { path: string } = {
      path: parsed.path ?? "/",
      httpOnly: parsed.httpOnly,
    };
    if (parsed.secure !== undefined) opts.secure = parsed.secure;
    if (parsed.sameSite !== undefined) opts.sameSite = parsed.sameSite;
    if (parsed.maxAge !== undefined) opts.maxAge = parsed.maxAge;
    if (parsed.expires !== undefined) opts.expires = parsed.expires;
    if (parsed.domain !== undefined) opts.domain = parsed.domain;

    // The API percent-encodes a value on the wire and cookies.set encodes it again.
    cookies.set(parsed.name, decodeCookieValue(parsed.value), opts);
  }
}

function decodeCookieValue(value: string): string {
  try {
    return decodeURIComponent(value);
  } catch (error) {
    if (error instanceof URIError) return value;
    throw error;
  }
}

/** Whether another header of the same name carries a Domain attribute. */
function hasDomainWideSibling(setCookieHeaders: readonly string[], name: string): boolean {
  return setCookieHeaders.some((header) => {
    const parsed = parseSetCookieHeader(header);
    return parsed?.name === name && parsed.domain !== undefined;
  });
}

interface ParsedSetCookie {
  name: string;
  value: string;
  path?: string;
  domain?: string;
  httpOnly: boolean;
  secure?: boolean;
  sameSite?: "lax" | "strict" | "none";
  maxAge?: number;
  expires?: Date;
  isDeletion: boolean;
}

function parseSetCookieHeader(header: string): ParsedSetCookie | null {
  const parts = header.split(";").map((p) => p.trim());
  const first = parts.shift();
  if (!first) return null;

  const eqIdx = first.indexOf("=");
  if (eqIdx < 0) return null;

  const name = first.slice(0, eqIdx).trim();
  const value = first.slice(eqIdx + 1).trim();
  if (!name) return null;

  const result: ParsedSetCookie = { name, value, httpOnly: false, isDeletion: false };

  for (const part of parts) {
    if (!part) continue;
    const eq = part.indexOf("=");
    const rawKey = eq < 0 ? part : part.slice(0, eq);
    const val = eq < 0 ? "" : part.slice(eq + 1).trim();
    const key = rawKey.trim().toLowerCase();

    switch (key) {
      case "path":
        result.path = val;
        break;
      case "domain":
        result.domain = val;
        break;
      case "httponly":
        result.httpOnly = true;
        break;
      case "secure":
        result.secure = true;
        break;
      case "samesite": {
        const normalized = val.toLowerCase();
        if (normalized === "lax" || normalized === "strict" || normalized === "none") {
          result.sameSite = normalized;
        }
        break;
      }
      case "max-age": {
        const n = Number.parseInt(val, 10);
        if (!Number.isNaN(n)) result.maxAge = n;
        break;
      }
      case "expires": {
        const exp = new Date(val);
        if (!Number.isNaN(exp.getTime())) result.expires = exp;
        break;
      }
    }
  }

  // Treat as deletion if the server has explicitly expired the cookie:
  // empty value plus either Max-Age<=0 or an Expires in the past.
  const now = Date.now();
  const expiredByMaxAge = result.maxAge !== undefined && result.maxAge <= 0;
  const expiredByExpires = result.expires !== undefined && result.expires.getTime() <= now;
  if (value === "" && (expiredByMaxAge || expiredByExpires)) {
    result.isDeletion = true;
  }

  return result;
}
