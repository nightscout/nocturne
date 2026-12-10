/**
 * Authentication Interceptor for API Client
 *
 * Intercepts 401 Unauthorized responses and redirects to login page.
 */

import { browser } from "$app/env";
import { signInAddress } from "#lib/navigation/sign-in-address.js";
import { isAnonymousHost } from "#lib/wrapped-host.js";

const REMOTE_CALL_PATH = "/_app/remote/";
const SELF_ANSWERING_PAGES = ["/auth/login", "/auth/recovery"];

/**
 * Auth interceptor state
 */
class AuthInterceptorState {
  private isRedirecting = false;
  private _isGuestSession = false;
  private baseDomain: string | null = null;

  /**
   * Mark the current session as a guest session.
   * Guest sessions should not redirect to login on 401 — the guest has
   * limited scopes and some endpoints are expected to reject access.
   */
  setGuestSession(isGuest: boolean): void {
    this._isGuestSession = isGuest;
  }

  /** The base domain, which the browser learns only from the root layout's data. */
  setBaseDomain(baseDomain: string | null | undefined): void {
    this.baseDomain = baseDomain ?? null;
  }

  get isGuestSession(): boolean {
    return this._isGuestSession;
  }

  /**
   * Redirect to login page with return URL
   */
  redirectToLogin(): void {
    if (this.isRedirecting || this._isGuestSession) {
      return;
    }

    if (!browser) {
      return;
    }

    // Public share-host viewers are anonymous by design: the tenant shares only some data
    // categories, so a 401 on an unshared one is expected and must not bounce the viewer to
    // login — they have no account to sign into. Mirrors the guest-session exemption above. A
    // public year-in-review viewer has no account on the instance either.
    if (isAnonymousHost(window.location.hostname, this.baseDomain)) {
      return;
    }

    // The sign-in and recovery pages answer their own 401: a recovery session that ran out, a
    // spent enrolment or a refused code. Other /auth/ pages (linking a bot account) hold a session.
    if (SELF_ANSWERING_PAGES.some((page) => window.location.pathname.startsWith(page))) {
      return;
    }

    this.isRedirecting = true;

    window.location.href = signInAddress(window.location.pathname + window.location.search);
  }

  /**
   * Reset the interceptor state (for testing)
   */
  reset(): void {
    this.isRedirecting = false;
    this._isGuestSession = false;
    this.baseDomain = null;
  }
}

// Singleton instance
export const authInterceptorState = new AuthInterceptorState();

/**
 * Sends the person to sign in when the API refuses a browser client's call with
 * 401. A refusal from a sign-in endpoint itself is left to its caller, which
 * would otherwise loop.
 */
export function createAuthenticatedFetch(
  originalFetch: (url: RequestInfo, init?: RequestInit) => Promise<Response>
): (url: RequestInfo, init?: RequestInit) => Promise<Response> {
  return async (url: RequestInfo, init?: RequestInit): Promise<Response> => {
    const response = await originalFetch(url, init);
    if (response.status !== 401 || !browser) return response;

    const urlString = typeof url === "string" ? url : url.toString();
    const signInCall =
      urlString.includes("/api/auth/") ||
      urlString.includes("/api/local-auth/");
    if (signInCall) return response;

    authInterceptorState.redirectToLogin();
    return response;
  };
}

/**
 * Sends the person to sign in when the server refuses a remote command or form with 401.
 *
 * `redirect` is not allowed in a command, so the generated 401 arm throws `error(401)`, which
 * SvelteKit answers with a 200 whose body carries the status, and rejects at the call site.
 * Every command and form posts through the global `fetch`, so this is the one place that sees the
 * refusal for all of them. A query is sent with GET and redirects on the server.
 */
export function createRemoteSignInFetch(originalFetch: typeof fetch): typeof fetch {
  return async (input, init) => {
    const response = await originalFetch(input, init);
    if (init?.method === "POST" && isRemoteCall(input) && (await refusedAsUnauthorized(response))) {
      authInterceptorState.redirectToLogin();
    }
    return response;
  };
}

function isRemoteCall(input: RequestInfo | URL): boolean {
  const url = typeof input === "string" ? input : input instanceof URL ? input.href : input.url;
  return new URL(url, window.location.href).pathname.startsWith(REMOTE_CALL_PATH);
}

async function refusedAsUnauthorized(response: Response): Promise<boolean> {
  const body: unknown = await response.clone().json().catch(() => null);
  if (typeof body !== "object" || body === null || !("type" in body) || body.type !== "error") return false;
  const error = "error" in body ? body.error : null;
  return typeof error === "object" && error !== null && "status" in error && error.status === 401;
}
