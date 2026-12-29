import { isInternalOnlyApiPath } from "#lib/server/internal-only-api-paths.js";
import { isCrossSiteFormRequest, isProxiedApiPath, isWebAppApiPath } from "#lib/server/csrf.js";
import { randomUUID } from "#lib/utils/index.js";
import { isRecord, nonEmptyString } from "#lib/utils/type-guards.js";
import { fillHeadScripts } from "#lib/server/head-scripts.js";
import { applySecurityHeaders, parseFrameAncestors } from "#lib/server/security-headers.js";
import {
  MARKETING_URL,
  ALLOWED_FRAME_ANCESTORS,
  CONTENT_SECURITY_POLICY_REPORT_ONLY,
} from "$app/env/private";
import { PUBLIC_DEFAULT_LANGUAGE } from "$app/env/public";
import { building, dev } from "$app/env";
import {
  getApiBaseUrl,
  createServerApiClient,
  type ServerHttpClientOptions,
} from "#lib/server/api-client-factory.js";
import { signInAddressForRequest } from "#lib/server/request-sign-in.js";
import { unexpectedError } from "#lib/api/remote-messages.svelte.js";
import { answerUnauthorizedCommand, answerUnauthorizedQuery } from "#lib/server/unauthorized.js";
import { isApiOutage } from "#lib/api/api-outage.js";
import { forgetSession, getCachedSession, sessionCacheKey } from "#lib/server/session-cache.js";
import { applyGrant } from "#lib/server/resolve-permissions.js";
import { authenticateGuestSession } from "#lib/server/guest-session-auth.js";
import { mintDemoSession } from "#lib/server/demo-session.js";
import {
  sequence,
  type Handle,
  type HandleFetch,
  type HandleServerError,
  type ServerInit,
} from "@sveltejs/kit/hooks";
import type { SessionInfo } from "@nocturne/api-client";
import type { AuthUser } from "./app.d";
import { AUTH_COOKIE_NAMES, readPendingIdentityLink } from "#lib/config/auth-cookies.js";
import { buildProxyHeaders, buildProxyResponseHeaders } from "#lib/server/api-proxy-headers.js";
import { CLIENT_IP_HEADER, clientAddressHeaders } from "#lib/server/client-address.js";
import { INSTANCE_KEY_HEADER } from "#lib/server/instance-key.js";

import {
  getOriginalProto,
  getEffectiveHost,
  getOriginalHost,
  isShareHost,
  setupSlugToPrepend,
  withSetupSlug,
} from "#lib/server/request-host.js";
import { isWrappedHost } from "#lib/wrapped-host.js";
import { WRAPPED_HOST_ATTRIBUTE } from "#lib/wrapped-host-document.js";
import { wrappedHostAllows } from "#lib/server/wrapped-host-gate.js";
import { redactCapabilityText, redactCapabilityUrl } from "#lib/server/telemetry-redaction.js";

import {
  STATIC_ASSET_PREFIXES,
  TENANT_INACTIVE_PATH,
  statusProbeRedirect,
} from "#lib/server/public-routes.js";
import { SHARE_UNAVAILABLE_PATH } from "#lib/share-host.js";
import { installRequestScopedBitsIdCounter, withFreshBitsIdCounter } from "#lib/server/bits-id.js";
import { runWithLocale, loadLocales } from "wuchale/load-utils/server";
import * as main from "@nocturne/translations/main.loader.server.svelte.js";
import * as js from "@nocturne/translations/js.loader.server.js";
import { locales } from "@nocturne/translations/data.js";
import supportedLocales from "@nocturne/locales";
import { renderRootClasses } from "#lib/server/root-class-html.js";
import { earlyHintsLink } from "#lib/server/link-header.js";
import { catalogPreload } from "#lib/server/locale-catalog.js";
import { preloadsAfterContent } from "#lib/server/preload-order.js";
import { LANGUAGE_COOKIE_NAME, resolveLanguage } from "#lib/stores/appearance-store.svelte.js";

// Await so no request can render before catalogs are registered: a lookup
// against an unloaded runtime silently renders every message as ''.
await loadLocales(main.key, main.loadCount, main.loadCatalog, locales);

await loadLocales(js.key, js.loadCount, js.loadCatalog, locales);

// Turn off SSL validation during development for self-signed certs
if (dev) {
  process.env.NODE_TLS_REJECT_UNAUTHORIZED = "0";
}

/** Shown for an error thrown before the request has a language. */
// @wc-ignore
const UNEXPECTED_ERROR = "Nocturne could not do this. Try again.";

/**
 * How long the access token must still live once a page's session check is done. A page can send
 * reads after its response is made, when a rotation's cookies no longer reach the browser and the
 * token family would go on without it. The API judges the token as a read starts, so this has to
 * cover the time to the last start, not to the last answer. A browser that never gets the renewed
 * cookies presents the old refresh token once its access token ends, and the API redeems it again.
 */
const PAGE_TOKEN_LIFE_MS = 20_000;

/** Whether the request's reads may still run after its response is made: only a document streams. */
function mayOutliveResponse(event: Parameters<Handle>[0]["event"]): boolean {
  return (
    event.request.method === "GET" &&
    !event.isRemoteRequest &&
    !event.isDataRequest &&
    !isProxiedApiPath(event.url.pathname) &&
    !event.locals.mintedSession
  );
}

function endsDuringPage(session: SessionInfo): boolean {
  if (!session.isAuthenticated || session.isPlatformAccessGrant || !session.expiresAt) return false;
  return new Date(session.expiresAt).getTime() - Date.now() < PAGE_TOKEN_LIFE_MS;
}

/**
 * Has the API rotate the session now, by presenting the refresh token alone. Null when it does not:
 * the access token the page came with is still good.
 */
async function renewSession(
  apiBaseUrl: string,
  options: ServerHttpClientOptions
): Promise<SessionInfo | null> {
  try {
    const renewed = await createServerApiClient(apiBaseUrl, fetch, options).oidc.getSession();
    return renewed.isAuthenticated ? renewed : null;
  } catch (error) {
    console.error("Failed to renew the session ahead of a page:", error);
    return null;
  }
}

/** Auth handler - extracts session from cookies and validates with API */
const authHandle: Handle = async ({ event, resolve }) => {
  // Initialize auth state as unauthenticated
  event.locals.user = null;
  event.locals.isAuthenticated = false;
  event.locals.isPlatformAdmin = false;
  event.locals.isPlatformAccessGrant = false;
  event.locals.isHandedOffSession = false;

  const apiBaseUrl = getApiBaseUrl();

  if (!apiBaseUrl) {
    return resolve(event);
  }

  // The share host is anonymous for everyone, including the owner of the data behind it: a
  // share link has to show its sender exactly what it shows a stranger. Session cookies are
  // scoped to ".{base-domain}", so the browser now presents them here too — leave them
  // unread. The API applies the same rule (AuthenticationMiddleware returns an unauthenticated
  // context whenever ShareAccess is set), so this keeps SSR agreeing with it rather than
  // rendering a signed-in shell over an anonymous API. The wrapped host holds one published
  // snapshot and no tenant, so the same holds there.
  if (event.locals.isAnonymousHost) {
    return resolve(event);
  }

  // Check for auth cookie
  const authCookie = event.cookies.get("IsAuthenticated");
  let accessToken = event.cookies.get(AUTH_COOKIE_NAMES.accessToken);
  let refreshToken = event.cookies.get(AUTH_COOKIE_NAMES.refreshToken);

  if (!authCookie && !accessToken) {
    const minted = event.cookies.get(AUTH_COOKIE_NAMES.guestSession)
      ? null
      : await mintDemoSession(event, apiBaseUrl, fetch);
    if (!minted) {
      await authenticateGuestSession(event, apiBaseUrl, fetch);
      return resolve(event);
    }
    event.locals.mintedSession = minted;
    ({ accessToken, refreshToken } = minted);
  }

  const mayWrite = event.request.method !== "GET" && event.request.method !== "HEAD";
  let sessionKey: string | null = null;
  try {
    // Create a temporary API client with auth tokens for session validation.
    // `responseCookies` lets the client forward any auth-cookie rotations
    // performed by the API (via SessionCookieHandler auto-refresh) back to
    // the browser, so rotated refresh tokens don't silently disappear.
    const platformAccessToken = event.cookies.get(AUTH_COOKIE_NAMES.platformAccess);
    const forwardedHost = getEffectiveHost(event.locals);
    const authExtraHeaders: Record<string, string> = {
      "X-Forwarded-Proto": getOriginalProto(event.request),
    };
    if (forwardedHost) authExtraHeaders["X-Forwarded-Host"] = forwardedHost;
    sessionKey = sessionCacheKey([
      accessToken,
      refreshToken,
      platformAccessToken,
      forwardedHost,
      authExtraHeaders["X-Forwarded-Proto"],
    ]);
    const sessionClient: ServerHttpClientOptions = {
      refreshToken,
      platformAccessToken,
      extraHeaders: authExtraHeaders,
      responseCookies: event.cookies,
      rawSetCookies: event.locals.rawSetCookies,
    };
    let session = await getCachedSession(
      sessionKey,
      async () => {
        let cacheable = true;
        const observingFetch: typeof fetch = async (input, init) => {
          const response = await fetch(input, init);
          if (response.headers.getSetCookie().length > 0) cacheable = false;
          return response;
        };
        const apiClient = createServerApiClient(apiBaseUrl, observingFetch, {
          accessToken,
          ...sessionClient,
        });
        return { session: await apiClient.oidc.getSession(), cacheable };
      },
      { fresh: mayWrite }
    );
    if (refreshToken && mayOutliveResponse(event) && endsDuringPage(session)) {
      session = (await renewSession(apiBaseUrl, sessionClient)) ?? session;
    }

    if (session?.isAuthenticated && session.subjectId) {
      const user: AuthUser = {
        subjectId: session.subjectId,
        name: session.name ?? "User",
        email: session.email,
        roles: session.roles ?? [],
        permissions: session.permissions ?? [],
        expiresAt: session.expiresAt,
        preferredLanguage: session.preferredLanguage ?? undefined,
        preferences: session.preferences ?? undefined,
        defaultGlucoseUnits: session.defaultGlucoseUnits ?? undefined,
        avatarUrl: session.avatarUrl ?? undefined,
      };

      event.locals.user = user;
      event.locals.isAuthenticated = true;
      event.locals.isPlatformAdmin = session.isPlatformAdmin ?? false;
      event.locals.isPlatformAccessGrant = session.isPlatformAccessGrant ?? false;
      event.locals.isHandedOffSession = session.isHandedOff ?? false;
      // A person with a session of their own goes to sign in once it ends, not to the guest link.
      if (event.cookies.get(AUTH_COOKIE_NAMES.guestLinkMarker) !== undefined) {
        event.cookies.delete(AUTH_COOKIE_NAMES.guestLinkMarker, { path: "/" });
      }

      // Effective permissions (granted scopes and history window) for the current tenant. Absent
      // where the permissions endpoint would refuse the caller, which leaves them defaulting empty.
      applyGrant(event.locals, session.grant);
    }
  } catch (error) {
    // Log but don't fail the request - user will be treated as unauthenticated
    console.error("Failed to validate session:", error);
    if (isApiOutage(error)) event.locals.sessionUnreadable = true;
  }

  if (!mayWrite || sessionKey === null) return resolve(event);
  try {
    return await resolve(event);
  } finally {
    forgetSession(sessionKey);
  }
};

/**
 * Status bodies of the hosts whose probe last answered ready (`READY_STATUS`), with when each
 * answer expires. Only a ready body is remembered: a host entering setup or recovery is redirected
 * at most READY_TTL_MS late, while the API keeps refusing its data calls meanwhile; a host that is
 * not ready, including one answering "setup_required" or "error", is probed every request. The body
 * depends only on the host (the API resolves the tenant from it and caches the document per
 * tenant), so a hit also answers getRequestStatus for any caller.
 */
const readyStatus = new Map<string, { body: App.TenantStatus; until: number }>();
const READY_TTL_MS = 10_000;
/** The status a ready host's document carries (StatusService). */
const READY_STATUS = "ok";
const READY_CACHE_MAX_HOSTS = 1_000;

function cachedReadyStatus(host: string | null): App.TenantStatus | undefined {
  const key = host ?? "";
  const entry = readyStatus.get(key);
  if (entry === undefined) return undefined;
  if (entry.until > Date.now()) return entry.body;
  readyStatus.delete(key);
  return undefined;
}

function cacheReadyStatus(host: string | null, body: App.TenantStatus): void {
  if (readyStatus.size >= READY_CACHE_MAX_HOSTS) readyStatus.clear();
  readyStatus.set(host ?? "", { body: Object.freeze(body), until: Date.now() + READY_TTL_MS });
}

/**
 * Static assets, the pages that ARE the setup/recovery/auth/share-unavailable/tenant-inactive
 * destinations (probing those would cause infinite redirect loops), and external webhook/bot
 * endpoints that must respond regardless of setup state — third-party services like Discord cannot
 * follow HTML redirects and will treat any non-2xx as a hard failure.
 */
function skipsStatusProbe(pathname: string): boolean {
  return (
    STATIC_ASSET_PREFIXES.some((p) => pathname.startsWith(p)) ||
    pathname.startsWith(SHARE_UNAVAILABLE_PATH) ||
    pathname.startsWith(TENANT_INACTIVE_PATH) ||
    pathname.startsWith("/setup") ||
    pathname.startsWith("/auth") ||
    isWebAppApiPath(pathname)
  );
}

/**
 * Asks the API for `host`'s status and remembers a ready answer (cacheReadyStatus).
 *
 * Deliberately NO instance key here: a valid instance-key request bypasses the API's setup/recovery
 * gate (TenantSetupMiddleware), so a privileged probe always sees 200 and can never detect
 * setup_required/recovery_mode, leaving the authenticated page load to run and 503 instead of
 * redirecting to /setup. Asking as an unprivileged visitor makes this gate observe the same 503 a
 * real user gets. No session either: the body does not vary by caller, and a credentialed call
 * could rotate the refresh token alongside authHandle's.
 */
async function fetchStatus(
  apiBaseUrl: string,
  host: string | null,
  proto: string
): Promise<App.StatusProbe> {
  try {
    const headers: Record<string, string> = { "X-Forwarded-Proto": proto };
    if (host) headers["X-Forwarded-Host"] = host;
    const apiClient = createServerApiClient(apiBaseUrl, fetch, { extraHeaders: headers });
    const body = await apiClient.status.getStatus();
    if (body.status === READY_STATUS) cacheReadyStatus(host, body);
    return { ok: true, body };
  } catch (error) {
    return { ok: false, error };
  }
}

/**
 * Starts the tenant status call ahead of authHandle, so it overlaps the session check instead of
 * following it. readinessHandle acts on its outcome and getRequestStatus hands its body to the
 * layouts, so a request makes at most one status call, and none on a host found ready within
 * READY_TTL_MS.
 */
const statusProbeHandle: Handle = async ({ event, resolve }) => {
  const apiBaseUrl = getApiBaseUrl();
  // The wrapped host has no tenant whose setup or recovery state could redirect it.
  if (!apiBaseUrl || event.locals.isWrappedHost || skipsStatusProbe(event.url.pathname)) {
    return resolve(event);
  }

  const probeHost = getEffectiveHost(event.locals);
  const cached = cachedReadyStatus(probeHost);
  if (cached) {
    event.locals.statusPromise = Promise.resolve(cached);
    return resolve(event);
  }

  const probe = fetchStatus(apiBaseUrl, probeHost, getOriginalProto(event.request));
  event.locals.statusProbe = probe;
  event.locals.statusPromise = probe.then((result) => (result.ok ? result.body : null));
  return resolve(event);
};

/**
 * The tenant the API resolves on `host` itself (its status's `tenantSlug`): null or undefined when
 * it resolves none, or when its status cannot be read.
 */
async function hostTenantSlug(host: string, request: Request): Promise<string | null | undefined> {
  const cached = cachedReadyStatus(host);
  if (cached) return cached.tenantSlug;
  const apiBaseUrl = getApiBaseUrl();
  // Stryker disable next-line ConditionalExpression: its false variant is equivalent (without a base URL the status call fails into the same null); the true variant fails the single-site test, but Stryker cannot waive one variant alone
  if (!apiBaseUrl) return null;
  const answer = await fetchStatus(apiBaseUrl, host, getOriginalProto(request));
  return answer.ok ? answer.body.tenantSlug : null;
}

/**
 * Resolves the host every API call of this request names (locals.effectiveHost). Only a request
 * carrying the setup cookie asks the API anything here: its own host's status, to see whether that
 * host already resolves the setup tenant (withSetupSlug).
 */
const setupHostHandle: Handle = async ({ event, resolve }) => {
  const host = getOriginalHost(event.request);
  const slug = setupSlugToPrepend(host, event.cookies);
  event.locals.effectiveHost =
    host && slug ? withSetupSlug(host, slug, await hostTenantSlug(host, event.request)) : host;
  return resolve(event);
};

/**
 * Readiness handler - detects setup/recovery mode and an unresolvable host, and redirects to the
 * destination each calls for.
 *
 * It does not gate on authentication: the API requires it unconditionally for tenant data (the
 * default-deny fallback policy, plus the anonymous public subject being granted only on a share
 * host), so there is no site-wide setting for this to mirror.
 */
const readinessHandle: Handle = async ({ event, resolve }) => {
  const probe = event.locals.statusProbe;
  if (!probe) {
    return resolve(event);
  }

  // The probe's answer is the failure it throws: a successful status means the instance is ready
  // and this gate has nothing to do.
  const result = await probe;
  if (result.ok) {
    return resolve(event);
  }

  const { error } = result;
  if (error && typeof error === "object" && "status" in error) {
    let body: Record<string, unknown> = {};
    try {
      const response = "response" in error ? error.response : undefined;
      const parsed: unknown = JSON.parse(typeof response === "string" ? response : "{}");
      if (isRecord(parsed)) body = parsed;
    } catch {
      // Couldn't parse — leave recoveryMode unset, which reads as "not ready"
    }

    const redirect = statusProbeRedirect({
      isShareHost: event.locals.isShareHost,
      apiStatus: error.status,
      recoveryMode: body.recoveryMode === true,
      errorCode: typeof body.error === "string" ? body.error : undefined,
      marketingUrl: MARKETING_URL,
    });

    if (redirect) {
      return new Response(null, {
        status: redirect.status,
        headers: { Location: redirect.location },
      });
    }
  }
  console.error("Failed to probe API readiness:", error);

  return resolve(event);
};

// This proxy is the only route from the edge to /api/v4 (the gateway sends /api/{**catch-all} here, less
// /api/v1 to /api/v3 without a cookie, which go to the API directly), so refusing a path of it here makes
// it internal-network-only. See internal-only-api-paths.

// Proxy handler for /api requests
const proxyHandle: Handle = async ({ event, resolve }) => {
  const path = event.url.pathname;
  if (isInternalOnlyApiPath(path)) {
    return new Response("Not Found", { status: 404 });
  }
  if (isProxiedApiPath(path)) {
    const apiBaseUrl = getApiBaseUrl();
    if (!apiBaseUrl) {
      throw new Error(
        "Neither NOCTURNE_API_URL nor PUBLIC_API_URL is defined. Please set one in your environment variables."
      );
    }

    // Construct the target URL
    const targetUrl = new URL(event.url.pathname + event.url.search, apiBaseUrl);

    const headers = buildProxyHeaders({
      requestHeaders: event.request.headers,
      effectiveHost: getEffectiveHost(event.locals),
      proto: getOriginalProto(event.request),
      isShareHost: event.locals.isShareHost,
      isWrappedHost: event.locals.isWrappedHost,
      cookies: event.cookies,
    });

    const proxyResponse = await fetch(targetUrl.toString(), {
      method: event.request.method,
      headers,
      body:
        event.request.method !== "GET" && event.request.method !== "HEAD"
          ? await event.request.arrayBuffer()
          : undefined,
      redirect: "manual",
    });

    // Return the proxied response
    return new Response(proxyResponse.body, {
      status: proxyResponse.status,
      statusText: proxyResponse.statusText,
      headers: buildProxyResponseHeaders(proxyResponse.headers),
    });
  }

  return resolve(event);
};

const apiClientHandle: Handle = async ({ event, resolve }) => {
  const apiBaseUrl = getApiBaseUrl();
  if (!apiBaseUrl) {
    throw new Error(
      "Neither NOCTURNE_API_URL nor PUBLIC_API_URL is defined. Please set one in your environment variables."
    );
  }

  // Get auth tokens from cookies to forward to the backend. None are read on a share or wrapped
  // host (see authHandle), which also keeps a token rotation from being triggered by a page that
  // is meant to be credential-free.
  const onShareHost = event.locals.isAnonymousHost;
  const minted = event.locals.mintedSession;
  const accessToken = onShareHost
    ? undefined
    : (minted?.accessToken ?? event.cookies.get(AUTH_COOKIE_NAMES.accessToken));
  const refreshToken = onShareHost
    ? undefined
    : (minted?.refreshToken ?? event.cookies.get(AUTH_COOKIE_NAMES.refreshToken));
  const guestSessionToken = onShareHost
    ? undefined
    : event.cookies.get(AUTH_COOKIE_NAMES.guestSession);
  const platformAccessToken = onShareHost
    ? undefined
    : event.cookies.get(AUTH_COOKIE_NAMES.platformAccess);
  const recoverySessionToken = onShareHost
    ? undefined
    : event.cookies.get(AUTH_COOKIE_NAMES.recoverySession);
  const trustedDeviceToken = onShareHost
    ? undefined
    : event.cookies.get(AUTH_COOKIE_NAMES.trustedDevice);
  const pendingIdentityLink = onShareHost
    ? undefined
    : readPendingIdentityLink(event.cookies, getOriginalProto(event.request));

  const extraHeaders: Record<string, string> = {
    "X-Forwarded-Proto": getOriginalProto(event.request),
    ...clientAddressHeaders(event),
  };

  // Forward the original Host for tenant resolution behind reverse proxies.
  const effectiveHost = getEffectiveHost(event.locals);
  if (effectiveHost) {
    extraHeaders["X-Forwarded-Host"] = effectiveHost;
  }

  // SvelteKit's fetch names `event.url.origin` when no origin is given, which behind the Vite dev
  // server is an internal address. The API compares the origin with the forwarded host and scheme.
  const browserOrigin = event.request.headers.get("origin");
  if (browserOrigin) extraHeaders["Origin"] = browserOrigin;

  // Create API client with SvelteKit's fetch, auth headers, and both tokens.
  // `responseCookies` lets any token rotation performed by the backend's
  // session middleware (during remote function / load function calls) flow
  // back to the browser as Set-Cookie on the outgoing SvelteKit response.
  //
  // NB: this client carries ONLY the end user's credentials (cookies) — it
  // deliberately does NOT attach the instance key. Forwarding the instance key
  // on user-originated requests elevated anonymous visitors to admin and
  // bypassed per-tenant public access. Only genuine service calls (bot
  // dispatch, webhooks) build their own instance-key client.
  event.locals.apiClient = createServerApiClient(apiBaseUrl, event.fetch, {
    accessToken,
    refreshToken,
    guestSessionToken,
    platformAccessToken,
    recoverySessionToken,
    trustedDeviceToken,
    pendingIdentityLink,
    extraHeaders,
    responseCookies: event.cookies,
    rawSetCookies: event.locals.rawSetCookies,
    signal: event.request.signal,
  });

  return resolve(event);
};

/**
 * Names the browser on every API request made with the event's fetch, so one that does not go
 * through `locals.apiClient` counts for the person who asked. A call with the instance key is the
 * web app's own.
 */
export const handleFetch: HandleFetch = ({ event, request, fetch }) => {
  const apiBaseUrl = getApiBaseUrl();
  if (
    apiBaseUrl &&
    new URL(request.url).origin === new URL(apiBaseUrl).origin &&
    !request.headers.has(CLIENT_IP_HEADER) &&
    !request.headers.has(INSTANCE_KEY_HEADER)
  ) {
    for (const [name, value] of Object.entries(clientAddressHeaders(event))) {
      request.headers.set(name, value);
    }
  }
  return fetch(request);
};

/** Runs once at server start, before the first request. Nothing here may delay that request. */
export const init: ServerInit = () => {
  if (building) return;
  import("#lib/server/bot/index.js")
    .then((bot) => bot.startBot())
    .catch((err: unknown) => console.warn("[bot] could not load the bot to start it:", err));
  import("#lib/server/bot/state-upkeep.js")
    .then((upkeep) => upkeep.startBotStateUpkeep())
    .catch((err: unknown) =>
      console.warn("[bot] could not load the bot to keep its state tidy:", err)
    );
};

export const handleError: HandleServerError = async ({ kind, error, event }) => {
  // An `error(...)` throw or a rejected remote argument already carries the status, message and
  // issues its caller reads. Returning nothing keeps them.
  if (kind === "app" || kind === "validation") return;

  const errorId = randomUUID();
  // SvelteKit's own message names the path.
  const logged = kind === "framework" ? redactCapabilityText(error.message) : error;
  console.error(`Error ID: ${errorId}`, logged);
  const { method, url } = event.request;
  console.log(`Error occurred during request: ${method} ${redactCapabilityUrl(url) ?? url}`);

  // SvelteKit's own errors (a 404, a 405) carry a message meant for the page.
  if (kind === "framework") return { message: error.message, errorId };

  // Extract meaningful error message
  let message: string | undefined;
  let details: string | undefined;

  if (error instanceof Error) {
    message = error.message;

    // Check for ApiException-style errors with response property
    const response =
      "response" in error && typeof error.response === "string" ? error.response : undefined;
    if (response) {
      try {
        const parsed: unknown = JSON.parse(response);
        const fields = isRecord(parsed) ? parsed : {};
        details = nonEmptyString(fields.error) ?? nonEmptyString(fields.message) ?? response;
      } catch {
        details = response;
      }
    }
  } else if (typeof error === "string") {
    message = error;
  }

  // Outside the `locale` handle there is no catalogue, and every text is then empty.
  return {
    message: message ?? (unexpectedError() || UNEXPECTED_ERROR),
    details,
    errorId,
  };
};

/** Parse Accept-Language header and find the best matching supported locale */
function parseAcceptLanguage(header: string | null, supported: Set<string>): string | null {
  if (!header) return null;

  // Parse Accept-Language header (e.g., "en-US,en;q=0.9,fr;q=0.8")
  const languages = header.split(",").map((lang) => {
    const [code, qValue] = lang.trim().split(";q=");
    return {
      code: code.split("-")[0].toLowerCase(), // Use primary language tag
      quality: qValue ? parseFloat(qValue) : 1.0,
    };
  });

  // Sort by quality descending
  languages.sort((a, b) => b.quality - a.quality);

  // Find the first supported language
  for (const { code } of languages) {
    if (supported.has(code)) {
      return code;
    }
  }

  return null;
}

/**
 * Resolve locale using priority cascade:
 *
 * 1. Query param override (?locale=fr)
 * 2. Cookie (nocturne-language) - synced from client localStorage
 * 3. User's backend preference (if authenticated)
 * 4. Environment default (PUBLIC_DEFAULT_LANGUAGE)
 * 5. Browser Accept-Language header
 * 6. Ultimate fallback: 'en'
 */
function resolveLocale(event: Parameters<Handle>[0]["event"]): string {
  // The wrapped host's page is cached publicly by URL alone, so nothing a viewer sends may change it.
  if (event.locals.isWrappedHost) return resolveLanguage(PUBLIC_DEFAULT_LANGUAGE);

  const supported = new Set(supportedLocales);

  // 1. Query param override
  const queryLocale = event.url.searchParams.get("locale");
  if (queryLocale && supported.has(queryLocale)) {
    return queryLocale;
  }

  // 2. Cookie (set by client from localStorage)
  const cookieLocale = event.cookies.get(LANGUAGE_COOKIE_NAME);
  if (cookieLocale && supported.has(cookieLocale)) {
    return cookieLocale;
  }

  // 3. User's backend preference (if authenticated)
  const userPreference = event.locals.user?.preferredLanguage;
  if (userPreference && supported.has(userPreference)) {
    return userPreference;
  }

  // 4. Environment default
  const envDefault = PUBLIC_DEFAULT_LANGUAGE;
  if (envDefault && supported.has(envDefault)) {
    return envDefault;
  }

  // 5. Browser Accept-Language header
  const acceptLang = event.request.headers.get("accept-language");
  const browserLocale = parseAcceptLanguage(acceptLang, supported);
  if (browserLocale) {
    return browserLocale;
  }

  // 6. Ultimate fallback
  return "en";
}

export const locale: Handle = async ({ event, resolve }) => {
  const locale = resolveLocale(event);
  return await runWithLocale(locale, () => resolve(event));
};

installRequestScopedBitsIdCounter();

// Each SSR request counts bits-ui element IDs from 0, as the client does, without
// its reset disturbing a render already in flight on another request.
const resetBitsId: Handle = ({ event, resolve }) => withFreshBitsIdCounter(() => resolve(event));

/**
 * Per-request facts every later handler shares, established before any of them run.
 *
 * The share-host classification is one of them: the auth handler, the /api proxy, and the API
 * client each have to stay credential-free there (see authHandle), and three separate readings of
 * the same host are three chances to drift.
 *
 * It also drains the raw Set-Cookie sink on the way out; see propagateAuthCookies. The wrapped host
 * sets no cookie at all, so there every cookie is dropped instead. And it takes the credential of a
 * capability link out of SvelteKit's root trace span (see telemetry-redaction).
 */
const requestContextHandle: Handle = async ({ event, resolve }) => {
  const host = getOriginalHost(event.request);
  event.locals.isShareHost = isShareHost(host);
  event.locals.isWrappedHost = isWrappedHost(host, process.env.BASE_DOMAIN);
  event.locals.isAnonymousHost = event.locals.isShareHost || event.locals.isWrappedHost;
  event.locals.rawSetCookies = [];
  event.locals.signInAddress = () => signInAddressForRequest(event);
  event.locals.answerUnauthorizedQuery = () => answerUnauthorizedQuery(event.locals);
  event.locals.answerUnauthorizedCommand = () => answerUnauthorizedCommand(event.locals);
  const tracedUrl = redactCapabilityUrl(event.url.href);
  if (tracedUrl !== undefined) event.tracing?.root?.setAttribute("http.url", tracedUrl);

  const response = await resolve(event);

  if (event.locals.isWrappedHost) {
    response.headers.delete("set-cookie");
    return response;
  }
  for (const header of event.locals.rawSetCookies) {
    response.headers.append("set-cookie", header);
  }

  return response;
};

// Wraps every response (SSR page, /api proxy, realtime ticket), not just the page document.
const securityHeadersHandle: Handle = async ({ event, resolve }) => {
  const response = await resolve(event);
  applySecurityHeaders(response.headers, {
    isShareHost: event.locals.isShareHost,
    isWrappedHost: event.locals.isWrappedHost,
    pathname: event.url.pathname,
    frameAncestors: parseFrameAncestors(ALLOWED_FRAME_ANCESTORS),
    reportOnly: CONTENT_SECURITY_POLICY_REPORT_ONLY,
  });
  return response;
};

const NO_COOKIES = { get: () => undefined };

/**
 * Marks the document as the wrapped host's for code that runs before any layout data
 * (isWrappedHostDocument).
 */
function markWrappedHostDocument(html: string): string {
  return html.replace("<html ", `<html ${WRAPPED_HOST_ATTRIBUTE} `);
}

const rootClassHandle: Handle = async ({ event, resolve }) => {
  // The wrapped host renders the default look for every viewer; see resolveLocale.
  const cookies = event.locals.isWrappedHost ? NO_COOKIES : event.cookies;
  let marked = !event.locals.isWrappedHost;
  let link = "";
  // The language the root layout's load picks in the browser, which has no Accept-Language and does
  // not read PUBLIC_DEFAULT_LANGUAGE, so it can differ from the one the page is rendered in.
  const catalog = () =>
    catalogPreload(
      resolveLanguage(
        event.url.searchParams.get("locale"),
        event.locals.user?.preferredLanguage,
        cookies.get(LANGUAGE_COOKIE_NAME)
      )
    );
  const response = await resolve(event, {
    // Every page's text is in this font, and the browser asks for a font only after the CSS.
    preload: ({ type, path }) => type === "js" || (type === "font" && path.includes("cabin-latin")),
    transformPageChunk: ({ html }) => {
      link ||= earlyHintsLink(html, event.url);
      const rendered = renderRootClasses(
        preloadsAfterContent(fillHeadScripts(html, event.locals), catalog()),
        cookies,
        event.locals
      );
      if (marked || !rendered.includes("<html ")) return rendered;
      marked = true;
      return markWrappedHostDocument(rendered);
    },
  });
  if (link !== "") response.headers.set("link", link);
  return response;
};

/**
 * Liveness probe for the Aspire health check. Answers before any auth or session work: probes carry
 * no cookies and no forwarded tenant host, so letting them fall through to the app would auto-login
 * (dev) and render the full dashboard SSR on every probe.
 */
const healthHandle: Handle = async ({ event, resolve }) => {
  if (event.url.pathname === "/health") {
    return new Response("ok", { headers: { "content-type": "text/plain" } });
  }
  return resolve(event);
};

/** Keeps the wrapped host to its own routes, and its routes to it (see wrappedHostAllows). */
const wrappedHostHandle: Handle = async ({ event, resolve }) => {
  const allowed = wrappedHostAllows({
    isWrappedHost: event.locals.isWrappedHost,
    requestPathname: new URL(event.request.url).pathname,
    routeId: event.route.id,
    isRemoteRequest: event.isRemoteRequest,
    method: event.request.method,
  });
  return allowed ? resolve(event) : new Response(null, { status: 404 });
};

// SvelteKit skips its own check in dev too.
const csrfHandle: Handle = async ({ event, resolve }) => {
  if (!dev && isCrossSiteFormRequest(event.request)) {
    const message = `Cross-site ${event.request.method} form submissions are forbidden`;
    return event.request.headers.get("accept") === "application/json"
      ? Response.json({ message }, { status: 403 })
      : new Response(message, { status: 403 });
  }
  return resolve(event);
};

// requestContextHandle comes first of the request-serving handlers: everything after it reads
// the facts it establishes.
//
// setupHostHandle runs ahead of every handler that calls the API, since each names its host.
//
// proxyHandle runs ahead of the status probe, authHandle and readinessHandle. A proxied call reads
// none of the locals they set and the API authenticates it and answers its setup/recovery state
// itself, so running them first cost every browser /api call three serial API round-trips, and let
// a session refresh in authHandle rotate the refresh token the proxy then forwarded stale.
export const handle: Handle = sequence(
  healthHandle,
  requestContextHandle,
  securityHeadersHandle,
  wrappedHostHandle,
  csrfHandle,
  setupHostHandle,
  proxyHandle,
  resetBitsId,
  rootClassHandle,
  statusProbeHandle,
  authHandle,
  readinessHandle,
  apiClientHandle,
  locale
);
