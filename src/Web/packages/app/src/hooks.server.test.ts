import { afterEach, beforeEach, describe, expect, it, onTestFinished, vi } from "vitest";
import type { RequestEvent } from "@sveltejs/kit";
import type { ResolveOptions } from "@sveltejs/kit/hooks";
// @ts-expect-error SvelteKit publishes no types for this entry point.
import * as kitInternal from "@sveltejs/kit/internal/server";
import { AUTH_COOKIE_NAMES } from "#lib/config/auth-cookies.js";
import { SETUP_TENANT_COOKIE } from "#lib/server/request-host.js";
import { CLIENT_IP_HEADER, CLIENT_IP_SIGNATURE_HEADER } from "#lib/server/client-address.js";
import { clearSessionCache } from "#lib/server/session-cache.js";
import type { ServerHttpClientOptions } from "#lib/server/api-client-factory.js";

const renderedWith = vi.hoisted(() => ({
  locales: [] as string[],
  rootClassCookies: [] as (string | undefined)[],
}));

// The real loaders read catalogs that only a wuchale build compiles.
vi.mock("wuchale/load-utils/server", () => ({
  loadLocales: async () => {},
  runWithLocale: (locale: string, fn: () => unknown) => {
    renderedWith.locales.push(locale);
    return fn();
  },
}));
vi.mock("@nocturne/translations/main.loader.server.svelte.js", () => ({
  key: "main",
  loadCount: 0,
  loadCatalog: () => ({}),
}));
vi.mock("@nocturne/translations/js.loader.server.js", () => ({
  key: "js",
  loadCount: 0,
  loadCatalog: () => ({}),
}));
vi.mock("@nocturne/translations/data.js", () => ({ locales: ["en"] }));
vi.mock("#lib/stores/appearance-store.svelte.js", () => ({
  LANGUAGE_COOKIE_NAME: "nocturne-language",
  resolveLanguage: (...candidates: (string | null | undefined)[]) =>
    candidates.find(Boolean) ?? "en",
}));
vi.mock("#lib/server/root-class-html.js", () => ({
  renderRootClasses: (html: string, cookies: { get(name: string): string | undefined }) => {
    renderedWith.rootClassCookies.push(cookies.get("nocturne-prefs"));
    return html;
  },
}));

const remoteMessages = vi.hoisted(() => ({ unexpectedError: vi.fn(() => "translated") }));
vi.mock("#lib/api/remote-messages.svelte.js", () => remoteMessages);

const env = vi.hoisted(() => ({
  instanceKey: undefined as string | undefined,
  devAutoLogin: undefined as string | undefined,
  frameAncestors: undefined as string | undefined,
  reportOnly: false,
}));
// `$app/env/public` resolves to the same stub module, so this mocks both.
vi.mock("$app/env/private", () => ({
  ForwardedHeaders__ForwardLimit: undefined,
  ForwardedHeaders__KnownNetworks: undefined,
  ForwardedHeaders__KnownProxies: undefined,
  PUBLIC_DEFAULT_LANGUAGE: undefined,
  PUBLIC_API_URL: undefined,
  MARKETING_URL: undefined,
  get ALLOWED_FRAME_ANCESTORS() {
    return env.frameAncestors;
  },
  get CONTENT_SECURITY_POLICY_REPORT_ONLY() {
    return env.reportOnly;
  },
  NOCTURNE_API_URL: undefined,
  get INSTANCE_KEY() {
    return env.instanceKey;
  },
  get NOCTURNE_DEV_AUTO_LOGIN() {
    return env.devAutoLogin;
  },
}));

const getSession = vi.fn();
const getStatus = vi.fn();
const getUploaderSetup = vi.fn();
const getServicesOverview = vi.fn();
const clientOptions: (ServerHttpClientOptions | undefined)[] = [];

// Every API client the hooks build (session, status probe, per-request) answers from these. Raw
// calls go through the real createServerHttpClient to the stubbed global fetch.
vi.mock("#lib/server/api-client-factory.js", async (importOriginal) => ({
  ...(await importOriginal<typeof import("#lib/server/api-client-factory.js")>()),
  getApiBaseUrl: () => "http://api.test",
  createServerApiClient: (_base: string, _fetch: unknown, options?: ServerHttpClientOptions) => {
    clientOptions.push(options);
    return {
      oidc: { getSession: () => getSession() },
      status: { getStatus: () => getStatus(options) },
      services: {
        getUploaderSetup: () => getUploaderSetup(options),
        getServicesOverview: () => getServicesOverview(options),
      },
    };
  },
}));

const botStart = vi.hoisted(() => ({ startBot: vi.fn() }));
vi.mock("#lib/server/bot/index.js", () => botStart);
vi.mock("#lib/server/bot/state-upkeep.js", () => ({ startBotStateUpkeep: () => () => {} }));

const { handle, handleError, handleFetch, init } = await import("./hooks.server");
/** Sets up the request store SvelteKit's server wraps `handle` in, which sequence() reads. */
const withRequestStore = (
  kitInternal as { with_request_store: <T>(store: unknown, fn: () => T) => T }
).with_request_store;
const { getRequestStatus } = await import("#lib/server/request-status.js");

describe("handleFetch", () => {
  async function sent(url: string, headers: Record<string, string> = {}) {
    env.instanceKey = "instance-key";
    const passed = vi.fn(async (_request: RequestInfo | URL) => new Response());
    try {
      await handleFetch({
        event: requestEvent("acme.example"),
        request: new Request(url, { headers }),
        fetch: passed,
      });
    } finally {
      env.instanceKey = undefined;
    }
    return (passed.mock.calls[0][0] as Request).headers;
  }

  it("names the browser on a request to the API", async () => {
    const headers = await sent("http://api.test/api/oauth/device-approve");

    expect(headers.get(CLIENT_IP_HEADER)).toBe("127.0.0.1");
    expect(headers.get(CLIENT_IP_SIGNATURE_HEADER)).toBeTruthy();
  });

  it("keeps the address a request already names", async () => {
    const headers = await sent("http://api.test/api/v4/status", {
      [CLIENT_IP_HEADER]: "203.0.113.4",
    });

    expect(headers.get(CLIENT_IP_HEADER)).toBe("203.0.113.4");
    expect(headers.has(CLIENT_IP_SIGNATURE_HEADER)).toBe(false);
  });

  it.each(["https://discord.com/api/users/@me", "http://api.test.example/api/v4/status"])(
    "names nobody on a request to %s",
    async (url) => {
      expect((await sent(url)).has(CLIENT_IP_HEADER)).toBe(false);
    }
  );

  it("names nobody on a call the web app makes for itself", async () => {
    const headers = await sent("http://api.test/api/v4/bot", { "X-Instance-Key": "hash" });

    expect(headers.has(CLIENT_IP_HEADER)).toBe(false);
  });
});

function deferred<T>() {
  let resolve!: (value: T) => void;
  let reject!: (reason: unknown) => void;
  const promise = new Promise<T>((res, rej) => {
    resolve = res;
    reject = rej;
  });
  return { promise, resolve, reject };
}

const signedIn = {
  IsAuthenticated: "true",
  [AUTH_COOKIE_NAMES.accessToken]: "access",
};

/** Cookies the hooks set on the outgoing response, in order. */
const cookieWrites: { name: string; value: string; opts: Record<string, unknown> }[] = [];
/** Cookies the hooks delete on the outgoing response, in order. */
const cookieDeletes: string[] = [];

function requestEvent(
  host: string,
  pathname = "/",
  cookies: Record<string, string> = {},
  routeId: string | null = "/(authenticated)"
) {
  const jar = new Map(Object.entries(cookies));
  const url = `https://${host}${pathname}`;
  return {
    url: new URL(url),
    route: { id: routeId },
    request: new Request(url, { headers: { "x-forwarded-host": host } }),
    cookies: {
      get: (name: string) => jar.get(name),
      getAll: () => [],
      set: (name: string, value: string, opts: Record<string, unknown>) => {
        cookieWrites.push({ name, value, opts });
      },
      delete: (name: string) => {
        cookieDeletes.push(name);
      },
    },
    locals: {},
    fetch,
    getClientAddress: () => "127.0.0.1",
  } as unknown as RequestEvent;
}

/**
 * Runs the hook chain with a resolve standing in for the layouts: it reads the tenant status the
 * way they do, so a request's status calls can be counted end to end.
 */
async function run(
  event: RequestEvent,
  page: (options?: ResolveOptions) => Response | Promise<Response> = () => new Response("page")
) {
  let layoutStatus: App.TenantStatus | null | undefined;
  const state = {
    tracing: { record_span: ({ fn }: { fn: (span: unknown) => unknown }) => fn({}) },
  };
  const response = await withRequestStore({ event, state }, () =>
    handle({
      event,
      resolve: async (resolved, options) => {
        layoutStatus = await getRequestStatus(resolved.locals);
        return page(options);
      },
    })
  );
  return { response, layoutStatus };
}

const ready = { status: "ok", tenantSlug: "acme", anonymousReadAccess: false };

let hostSeq = 0;
/** A host no earlier test has made ready, so the readiness cache starts cold for it. */
function freshHost() {
  hostSeq += 1;
  return `t${hostSeq}.nocturne.test`;
}

beforeEach(() => {
  clearSessionCache();
  getSession.mockReset();
  getStatus.mockReset();
  getUploaderSetup.mockReset();
  getServicesOverview.mockReset();
  getSession.mockResolvedValue({ isAuthenticated: true, subjectId: "s1", name: "Sam" });
  clientOptions.length = 0;
  cookieWrites.length = 0;
  cookieDeletes.length = 0;
  renderedWith.locales.length = 0;
  renderedWith.rootClassCookies.length = 0;
  env.instanceKey = undefined;
  env.devAutoLogin = undefined;
});

afterEach(() => {
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
});

describe("hooks: the sign-in address a remote function reads from locals", () => {
  const loginFor = (page: string) => `/auth/login?returnUrl=${encodeURIComponent(page)}`;

  /**
   * A query the browser calls: the endpoint is the event's URL, and only the Referer names the
   * page.
   */
  function browserQuery(host: string, referer: string) {
    const endpoint = `https://${host}/_app/remote/abc123/getThing`;
    const event = requestEvent(host, "/_app/remote/abc123/getThing", signedIn);
    return Object.assign(event, {
      isRemoteRequest: true,
      request: new Request(endpoint, { headers: { "x-forwarded-host": host, referer } }),
    });
  }

  it("is the page named by a same-origin Referer, for a query the browser calls", async () => {
    getStatus.mockResolvedValue(ready);
    const host = freshHost();
    const event = browserQuery(host, `https://${host}/people/wall?group=family`);

    await run(event);

    expect(event.locals.signInAddress()).toBe(loginFor("/people/wall?group=family"));
  });

  it("is the bare sign-in address for a query whose Referer is on another origin", async () => {
    getStatus.mockResolvedValue(ready);
    const event = browserQuery(freshHost(), "https://evil.test/steal");

    await run(event);

    expect(event.locals.signInAddress()).toBe("/auth/login");
  });

  it("is the page being rendered, for a page request", async () => {
    getStatus.mockResolvedValue(ready);
    const event = requestEvent(freshHost(), "/reports?range=7d", signedIn);

    await run(event);

    expect(event.locals.signInAddress()).toBe(loginFor("/reports?range=7d"));
  });

  it("is where a query whose caller is not signed in sends them", async () => {
    getStatus.mockResolvedValue(ready);
    const host = freshHost();
    const event = browserQuery(host, `https://${host}/people/wall?group=family`);

    await run(event);

    let thrown: unknown;
    try {
      event.locals.answerUnauthorizedQuery();
    } catch (answer) {
      thrown = answer;
    }
    expect(thrown).toMatchObject({
      status: 302,
      location: loginFor("/people/wall?group=family"),
    });
  });
});

/** What the generated client throws for a status the operation declares no response type for. */
function apiException(status: number) {
  return Object.assign(new Error("An unexpected server error occurred."), {
    status,
    response: "",
  });
}

describe("hooks: a session that would end while a page is still being sent", () => {
  const cookies = { ...signedIn, [AUTH_COOKIE_NAMES.refreshToken]: "refresh" };
  const endingIn = (seconds: number, name = "Sam") => ({
    isAuthenticated: true,
    subjectId: "s1",
    name,
    expiresAt: new Date(Date.now() + seconds * 1000),
  });
  const headers = {
    "Content-Type": "application/json",
    "x-forwarded-host": "acme.nocturne.test",
  };
  /** The options of each session check: only those clients are built before the page's own. */
  const sessionChecks = () => clientOptions.slice(0, getSession.mock.calls.length);

  beforeEach(() => getStatus.mockResolvedValue(ready));

  it("is renewed with the refresh token alone, on the response, before the page starts", async () => {
    const host = freshHost();
    await run(requestEvent(host));
    clientOptions.length = 0;
    const event = requestEvent(host, "/", cookies);
    const renewedJar = new Map<string, string>();
    const sent = event.cookies.get;
    event.cookies.get = (name: string) => renewedJar.get(name) ?? sent(name);
    event.cookies.set = (name: string, value: string) => void renewedJar.set(name, value);
    getSession.mockResolvedValueOnce(endingIn(10)).mockImplementationOnce(async () => {
      event.cookies.set(AUTH_COOKIE_NAMES.accessToken, "renewed-access", { path: "/" });
      event.cookies.set(AUTH_COOKIE_NAMES.refreshToken, "renewed-refresh", { path: "/" });
      return endingIn(900, "Renewed");
    });
    let checksAtPage = 0;

    await run(event, () => {
      checksAtPage = getSession.mock.calls.length;
      return new Response("page");
    });

    expect(checksAtPage).toBe(2);
    expect(sessionChecks().map((options) => options?.accessToken)).toEqual(["access", undefined]);
    expect(sessionChecks()[1]).toMatchObject({ refreshToken: "refresh" });
    expect(sessionChecks()[1]?.responseCookies).toBe(event.cookies);
    expect(event.locals.user?.name).toBe("Renewed");
    expect(clientOptions.at(-1)).toMatchObject({
      accessToken: "renewed-access",
      refreshToken: "renewed-refresh",
    });
  });

  it.each([
    ["its token lives long enough", endingIn(30), {}],
    ["it is a platform access grant", { ...endingIn(10), isPlatformAccessGrant: true }, {}],
    ["nobody is signed in", { ...endingIn(10), isAuthenticated: false }, {}],
    [
      "the request is a remote call, whose reads end first",
      endingIn(10),
      { isRemoteRequest: true },
    ],
    [
      "the request is for a page's data, which does not stream",
      endingIn(10),
      { isDataRequest: true },
    ],
    [
      "the request writes",
      endingIn(10),
      { request: new Request("https://acme.nocturne.test/", { method: "PUT", headers }) },
    ],
  ])("is left alone when %s", async (_why, session, overrides) => {
    getSession.mockResolvedValue(session);

    await run(Object.assign(requestEvent(freshHost(), "/", cookies), overrides));

    expect(getSession).toHaveBeenCalledTimes(1);
  });

  it("is left alone without a refresh token", async () => {
    getSession.mockResolvedValue(endingIn(10));

    await run(requestEvent(freshHost(), "/", signedIn));

    expect(getSession).toHaveBeenCalledTimes(1);
  });

  it.each([
    ["refused", () => Promise.resolve({ isAuthenticated: false })],
    ["lost", () => Promise.reject(new TypeError("fetch failed"))],
  ])("still signs the page in when the renewal is %s", async (_how, renewal) => {
    vi.spyOn(console, "error").mockImplementation(() => {});
    getSession.mockResolvedValueOnce(endingIn(10)).mockImplementationOnce(renewal);
    const event = requestEvent(freshHost(), "/", cookies);

    await run(event);

    expect(getSession).toHaveBeenCalledTimes(2);
    expect(event.locals.isAuthenticated).toBe(true);
    expect(event.locals.user?.name).toBe("Sam");
    expect(event.locals.sessionUnreadable).toBeUndefined();
  });
});

describe("hooks: a session read the API answers with an error", () => {
  beforeEach(() => {
    getStatus.mockResolvedValue(ready);
    vi.spyOn(console, "error").mockImplementation(() => {});
  });

  it.each([410, 422])(
    "treats a %i as a refusal, leaving the caller signed out rather than the session unreadable",
    async (status) => {
      getSession.mockRejectedValue(apiException(status));
      const event = requestEvent(freshHost(), "/", signedIn);

      const { response } = await run(event);

      expect(await response.text()).toBe("page");
      expect(event.locals.isAuthenticated).toBe(false);
      expect(event.locals.user).toBeNull();
      expect(event.locals.sessionUnreadable).toBeUndefined();
    }
  );

  it.each([500, 503])(
    "treats a %i as an outage, marking the session unreadable",
    async (status) => {
      getSession.mockRejectedValue(apiException(status));
      const event = requestEvent(freshHost(), "/", signedIn);

      await run(event);

      expect(event.locals.isAuthenticated).toBe(false);
      expect(event.locals.sessionUnreadable).toBe(true);
    }
  );
});

describe("hooks: a guest link that has ended", () => {
  const MARKER = AUTH_COOKIE_NAMES.guestLinkMarker;
  const GUEST = AUTH_COOKIE_NAMES.guestSession;
  const EXPIRES_AT = "2026-12-12T09:00:00.000Z";
  const DAY_MS = 24 * 60 * 60 * 1000;

  const markerWrites = () => cookieWrites.filter((write) => write.name === MARKER);

  beforeEach(() => {
    getStatus.mockResolvedValue(ready);
  });

  it("marks a live guest's browser until 30 days after the link ends, and does not refuse it", async () => {
    getSession.mockResolvedValue({
      isAuthenticated: true,
      subjectId: "guest",
      expiresAt: EXPIRES_AT,
    });
    const event = requestEvent(freshHost(), "/", { [GUEST]: "guest" });

    await run(event);

    expect(event.locals.isGuestSession).toBe(true);
    expect(event.locals.guestLinkExpired).toBe(false);
    expect(markerWrites()).toEqual([
      {
        name: MARKER,
        value: EXPIRES_AT,
        opts: expect.objectContaining({
          path: "/",
          httpOnly: true,
          expires: new Date(Date.parse(EXPIRES_AT) + 30 * DAY_MS),
        }),
      },
    ]);
  });

  it("writes no marker again while the link's end is unchanged, and does not refuse the guest", async () => {
    getSession.mockResolvedValue({
      isAuthenticated: true,
      subjectId: "guest",
      expiresAt: EXPIRES_AT,
    });
    const event = requestEvent(freshHost(), "/", {
      [GUEST]: "guest",
      [MARKER]: EXPIRES_AT,
    });

    await run(event);

    expect(markerWrites()).toEqual([]);
    expect(event.locals.guestLinkExpired).toBe(false);
  });

  it.each([
    ["no expiry", undefined],
    ["an expiry it cannot read", "not a date"],
  ])("writes no marker for a guest session with %s", async (_case, expiresAt) => {
    getSession.mockResolvedValue({
      isAuthenticated: true,
      subjectId: "guest",
      expiresAt,
    });
    const event = requestEvent(freshHost(), "/", { [GUEST]: "guest" });

    await run(event);

    expect(event.locals.isGuestSession).toBe(true);
    expect(markerWrites()).toEqual([]);
  });

  it("knows a link that ran out by time, whose guest cookie the browser has dropped", async () => {
    const event = requestEvent(freshHost(), "/", { [MARKER]: EXPIRES_AT });

    await run(event);

    expect(event.locals.isAuthenticated).toBe(false);
    expect(event.locals.guestLinkExpired).toBe(true);
  });

  it("knows a revoked link, whose guest cookie the API refuses", async () => {
    getSession.mockResolvedValue({ isAuthenticated: false });
    const event = requestEvent(freshHost(), "/", {
      [GUEST]: "guest",
      [MARKER]: EXPIRES_AT,
    });

    await run(event);

    expect(event.locals.guestLinkExpired).toBe(true);
  });

  it("does not take a visitor who never held a guest link for one", async () => {
    getSession.mockResolvedValue({ isAuthenticated: false });
    const event = requestEvent(freshHost(), "/", { [GUEST]: "guest" });

    await run(event);

    expect(event.locals.guestLinkExpired).toBe(false);
  });

  it("does not call the link ended when the API cannot be reached", async () => {
    vi.spyOn(console, "error").mockImplementation(() => {});
    getSession.mockRejectedValue(new TypeError("fetch failed"));
    const event = requestEvent(freshHost(), "/", {
      [GUEST]: "guest",
      [MARKER]: EXPIRES_AT,
    });

    await run(event);

    expect(event.locals.sessionUnreadable).toBe(true);
    expect(event.locals.guestLinkExpired).toBe(false);
  });

  it("clears the marker once the browser holds a session of its own", async () => {
    const event = requestEvent(freshHost(), "/", {
      ...signedIn,
      [MARKER]: EXPIRES_AT,
    });

    await run(event);

    expect(event.locals.isAuthenticated).toBe(true);
    expect(event.locals.guestLinkExpired).toBeUndefined();
    expect(cookieDeletes).toEqual([MARKER]);
  });

  it("answers a query and a command from an ended link with the link-expired refusal", async () => {
    const event = requestEvent(freshHost(), "/reports", {
      [MARKER]: EXPIRES_AT,
    });
    const expired = { status: 401, body: { code: "guest_link_expired" } };

    await run(event);

    expect(thrownBy(() => event.locals.answerUnauthorizedQuery())).toMatchObject(expired);
    expect(thrownBy(() => event.locals.answerUnauthorizedCommand())).toMatchObject(expired);
  });
});

function thrownBy(answer: () => never): unknown {
  try {
    answer();
  } catch (thrown) {
    return thrown;
  }
  throw new Error("the answer returned without throwing");
}

describe("hooks: the status probe", () => {
  it("starts the status probe and the session check together", async () => {
    const session = deferred<unknown>();
    const status = deferred<unknown>();
    getSession.mockReturnValue(session.promise);
    getStatus.mockReturnValue(status.promise);

    const pending = run(requestEvent(freshHost(), "/", signedIn));
    await vi.waitFor(() => expect(getSession).toHaveBeenCalledTimes(1));

    expect(getStatus).toHaveBeenCalledTimes(1);

    status.resolve(ready);
    session.resolve({ isAuthenticated: true, subjectId: "s1", name: "Sam" });
    await expect(pending).resolves.toMatchObject({ layoutStatus: ready });
  });

  it("hands the probe's answer to the layouts instead of asking again", async () => {
    getStatus.mockResolvedValue(ready);

    const { layoutStatus } = await run(requestEvent(freshHost(), "/", signedIn));

    expect(layoutStatus).toEqual(ready);
    expect(getStatus).toHaveBeenCalledTimes(1);
  });

  it("answers a host found ready within the TTL without a status call", async () => {
    const host = freshHost();
    getStatus.mockResolvedValue(ready);
    await run(requestEvent(host, "/", signedIn));
    getStatus.mockClear();

    const { layoutStatus } = await run(requestEvent(host, "/reports", signedIn));

    expect(getStatus).not.toHaveBeenCalled();
    expect(layoutStatus).toEqual(ready);
  });

  it("probes a ready host again once the TTL has passed", async () => {
    const host = freshHost();
    const now = Date.now();
    const clock = vi.spyOn(Date, "now").mockReturnValue(now);
    getStatus.mockResolvedValue(ready);
    await run(requestEvent(host, "/", signedIn));
    getStatus.mockClear();

    clock.mockReturnValue(now + 10_001);
    const later = { ...ready, anonymousReadAccess: true };
    getStatus.mockResolvedValue(later);
    const { layoutStatus } = await run(requestEvent(host, "/", signedIn));

    expect(getStatus).toHaveBeenCalledTimes(1);
    expect(layoutStatus).toEqual(later);
  });

  it("does not cache the API's error document", async () => {
    const host = freshHost();
    const failed = { status: "error", tenantSlug: "acme" };
    getStatus.mockResolvedValue(failed);
    const first = await run(requestEvent(host, "/", signedIn));
    getStatus.mockResolvedValue(ready);

    const second = await run(requestEvent(host, "/", signedIn));

    expect(first.layoutStatus).toEqual(failed);
    expect(second.layoutStatus).toEqual(ready);
    expect(getStatus).toHaveBeenCalledTimes(2);
  });

  it("does not cache a setup_required document", async () => {
    // An apex that gets its first tenant must stop reading as tenantless on the next request.
    const host = freshHost();
    const tenantless = { status: "setup_required", tenantSlug: null };
    getStatus.mockResolvedValue(tenantless);
    const first = await run(requestEvent(host, "/", signedIn));
    getStatus.mockResolvedValue(ready);

    const second = await run(requestEvent(host, "/", signedIn));

    expect(first.layoutStatus).toEqual(tenantless);
    expect(second.layoutStatus).toEqual(ready);
    expect(getStatus).toHaveBeenCalledTimes(2);
  });

  it("keys the cache by host", async () => {
    getStatus.mockResolvedValue(ready);
    await run(requestEvent(freshHost(), "/", signedIn));
    getStatus.mockClear();

    await run(requestEvent(freshHost(), "/", signedIn));

    expect(getStatus).toHaveBeenCalledTimes(1);
  });

  it("redirects a host awaiting setup, and probes it again on the next request", async () => {
    const host = freshHost();
    getStatus.mockRejectedValue({
      status: 503,
      response: JSON.stringify({ error: "setup_required", recoveryMode: false }),
    });

    const first = await run(requestEvent(host, "/", signedIn));
    const second = await run(requestEvent(host, "/", signedIn));

    expect(first.response.status).toBe(303);
    expect(first.response.headers.get("location")).toBe("/setup");
    expect(second.response.headers.get("location")).toBe("/setup");
    expect(getStatus).toHaveBeenCalledTimes(2);
  });

  it("redirects a host in recovery mode to the recovery sign-in", async () => {
    getStatus.mockRejectedValue({
      status: 503,
      response: JSON.stringify({ error: "recovery_mode_active", recoveryMode: true }),
    });

    const { response } = await run(requestEvent(freshHost(), "/", signedIn));

    expect(response.headers.get("location")).toBe("/auth/recovery");
  });

  it("renders with no status when the probe fails without a redirect", async () => {
    vi.spyOn(console, "error").mockImplementation(() => {});
    getStatus.mockRejectedValue({ status: 500 });

    const { response, layoutStatus } = await run(requestEvent(freshHost(), "/", signedIn));

    expect(response.status).toBe(200);
    expect(layoutStatus).toBeNull();
    expect(getStatus).toHaveBeenCalledTimes(1);
  });

  it("names no forwarded host when the request names none", async () => {
    getStatus.mockResolvedValue({ status: "setup_required", tenantSlug: null });
    const event = Object.assign(requestEvent(freshHost(), "/", signedIn), {
      request: new Request("https://internal/"),
    });

    await run(event);

    expect(getStatus).toHaveBeenCalledWith({ extraHeaders: { "X-Forwarded-Proto": "https" } });
  });

  it("does not probe the pages a failed probe redirects to", async () => {
    getStatus.mockRejectedValue({ status: 503, response: "{}" });

    const { response } = await run(requestEvent(freshHost(), "/setup", signedIn));

    expect(response.status).toBe(200);
  });
});

describe("hooks: the host the setup wizard's calls name", () => {
  const SETUP_TENANT = "acme";
  const inSetup = { ...signedIn, [SETUP_TENANT_COOKIE]: SETUP_TENANT };

  const forwardedHost = (options: ServerHttpClientOptions | undefined) =>
    options?.extraHeaders?.["X-Forwarded-Host"];

  /** The status the API answers on each host, as the tenant it resolves there. */
  function apiResolves(tenantOn: (host: string | undefined) => string | null) {
    getStatus.mockImplementation(async (options?: ServerHttpClientOptions) => ({
      status: "ok",
      tenantSlug: tenantOn(forwardedHost(options)),
    }));
  }

  /** A wizard step's remote call for the uploader setup and the services overview. */
  async function wizardCall(host: string, cookies: Record<string, string> = inSetup) {
    const event = Object.assign(
      requestEvent(
        host,
        "/_app/remote/abc123/getUploaderSetup",
        cookies,
        "/(unauthenticated)/setup"
      ),
      { isRemoteRequest: true }
    );
    const state = {
      tracing: { record_span: ({ fn }: { fn: (span: unknown) => unknown }) => fn({}) },
    };
    await withRequestStore({ event, state }, () =>
      handle({
        event,
        resolve: async (resolved) => {
          await resolved.locals.apiClient.services.getUploaderSetup("xdrip");
          await resolved.locals.apiClient.services.getServicesOverview();
          return new Response("{}");
        },
      })
    );
    return {
      uploaderSetup: forwardedHost(getUploaderSetup.mock.calls.at(-1)?.[0]),
      servicesOverview: forwardedHost(getServicesOverview.mock.calls.at(-1)?.[0]),
    };
  }

  it("names the apex of a single-site install, which already resolves the new tenant", async () => {
    const apex = freshHost();
    apiResolves((host) => (host === apex ? SETUP_TENANT : null));

    const called = await wizardCall(apex);

    expect(called).toEqual({ uploaderSetup: apex, servicesOverview: apex });
  });

  it("names the new tenant's host on a multi-site install, whose apex resolves no tenant", async () => {
    const apex = freshHost();
    apiResolves((host) => (host === `${SETUP_TENANT}.${apex}` ? SETUP_TENANT : null));

    const called = await wizardCall(apex);

    const tenantHost = `${SETUP_TENANT}.${apex}`;
    expect(called).toEqual({ uploaderSetup: tenantHost, servicesOverview: tenantHost });
  });

  it("names the new tenant's host when the apex resolves another tenant", async () => {
    const apex = freshHost();
    apiResolves(() => "other");

    expect((await wizardCall(apex)).uploaderSetup).toBe(`${SETUP_TENANT}.${apex}`);
  });

  it("names the new tenant's host while the apex status cannot be read", async () => {
    // The apex answers 503 setup_required until the new tenant's owner is registered.
    const apex = freshHost();
    getStatus.mockRejectedValue({ status: 503, response: '{"error":"setup_required"}' });

    expect((await wizardCall(apex)).uploaderSetup).toBe(`${SETUP_TENANT}.${apex}`);
  });

  it("asks the apex for its status, as no one", async () => {
    const apex = freshHost();
    apiResolves(() => SETUP_TENANT);

    await wizardCall(apex);

    const asked = getStatus.mock.calls.map(([options]) => options as ServerHttpClientOptions);
    expect(asked).toEqual([
      { extraHeaders: { "X-Forwarded-Host": apex, "X-Forwarded-Proto": "https" } },
    ]);
  });

  it("answers the next wizard call from the apex's ready status within the TTL", async () => {
    const apex = freshHost();
    apiResolves(() => SETUP_TENANT);
    await wizardCall(apex);
    getStatus.mockClear();

    const called = await wizardCall(apex);

    expect(getStatus).not.toHaveBeenCalled();
    expect(called.uploaderSetup).toBe(apex);
  });

  it("asks no status without the setup cookie", async () => {
    const apex = freshHost();

    const called = await wizardCall(apex, signedIn);

    expect(getStatus).not.toHaveBeenCalled();
    expect(called.uploaderSetup).toBe(apex);
  });

  it("asks no status on a share host, and names it unchanged", async () => {
    const share = "k7m2q9x4r3wt.share.nocturne.test";

    const called = await wizardCall(share);

    expect(getStatus).not.toHaveBeenCalled();
    expect(called.uploaderSetup).toBe(share);
  });

  it("makes one status call for a page on a single-site apex, shared with the probe", async () => {
    const apex = freshHost();
    apiResolves(() => SETUP_TENANT);

    const { layoutStatus } = await run(requestEvent(apex, "/", inSetup));

    expect(getStatus).toHaveBeenCalledTimes(1);
    expect(layoutStatus).toMatchObject({ tenantSlug: SETUP_TENANT });
  });
});

describe("hooks: the origin the API is told", () => {
  it("is the browser's own, beside the host and scheme it browsed to", async () => {
    getStatus.mockResolvedValue(ready);
    const host = freshHost();
    // The address the Vite dev server and a container see is not the one the browser browsed to.
    const event = Object.assign(requestEvent(host, "/", signedIn), {
      request: new Request("http://web:5173/", {
        method: "POST",
        headers: {
          "x-forwarded-host": host,
          "x-forwarded-proto": "https",
          "content-type": "application/json",
          origin: `https://${host}`,
        },
      }),
    });
    await run(event);

    expect(clientOptions.at(-1)?.extraHeaders).toMatchObject({
      Origin: `https://${host}`,
      "X-Forwarded-Host": host,
      "X-Forwarded-Proto": "https",
    });
  });
});

describe("hooks: the wrapped host", () => {
  const WRAPPED = "wrapped.nocturne.test";
  const PAGE_ROUTE = "/(wrapped-public)/wrapped-link/[token=wrappedToken]";
  const TOKEN = "0123456789abcdef";

  beforeEach(() => vi.stubEnv("BASE_DOMAIN", "nocturne.test"));
  afterEach(() => vi.unstubAllEnvs());

  it("serves its public page with no session check, no status probe and no credential", async () => {
    getStatus.mockResolvedValue(ready);
    const event = requestEvent(WRAPPED, `/${TOKEN}`, signedIn, PAGE_ROUTE);
    const { response } = await run(event);

    expect(await response.text()).toBe("page");
    expect(getSession).not.toHaveBeenCalled();
    expect(event.locals.statusProbe).toBeUndefined();
    const pageClient = clientOptions.at(-1);
    expect(pageClient?.accessToken).toBeUndefined();
    expect(pageClient?.refreshToken).toBeUndefined();
    expect(pageClient?.extraHeaders?.["X-Forwarded-Host"]).toBe(WRAPPED);
    expect(response.headers.get("Referrer-Policy")).toBe("no-referrer");
  });

  it("answers every app page and remote function with an empty 404 and asks the API nothing", async () => {
    for (const [path, route] of [
      ["/", "/(authenticated)"],
      ["/settings/sharing", "/(authenticated)/settings/sharing"],
      ["/auth/login", "/(unauthenticated)/auth/login"],
      ["/_app/remote/x/getStory", null],
    ] as const) {
      const { response } = await run(requestEvent(WRAPPED, path, signedIn, route));
      expect(response.status, path).toBe(404);
      expect(await response.text(), path).toBe("");
    }
    expect(getSession).not.toHaveBeenCalled();
    expect(getStatus).not.toHaveBeenCalled();
  });

  it("proxies only reads of the public prefix, without the cookie or the Authorization header", async () => {
    const upstream = vi.fn(async () => new Response("{}", { status: 200 }));
    vi.stubGlobal("fetch", upstream);
    const withCredentials = (path: string, method = "GET") => {
      const event = requestEvent(WRAPPED, path, signedIn, null);
      return Object.assign(event, {
        request: new Request(`https://${WRAPPED}${path}`, {
          method,
          headers: {
            "x-forwarded-host": WRAPPED,
            cookie: "nocturne-at=secret",
            authorization: "Bearer secret",
          },
        }),
      });
    };

    const read = await run(withCredentials(`/api/v4/public/wrapped/${TOKEN}`));
    expect(read.response.status).toBe(200);
    const [url, init] = upstream.mock.calls[0]! as unknown as [string, RequestInit];
    expect(url).toBe(`http://api.test/api/v4/public/wrapped/${TOKEN}`);
    const sent = new Headers(init.headers);
    expect(sent.has("cookie")).toBe(false);
    expect(sent.has("authorization")).toBe(false);
    expect(sent.get("x-forwarded-host")).toBe(WRAPPED);

    upstream.mockClear();
    for (const [path, method] of [
      ["/api/v4/entries", "GET"],
      ["/api/v1/entries.json", "GET"],
      [`/api/v4/public/wrapped/${TOKEN}`, "POST"],
    ]) {
      const { response } = await run(withCredentials(path!, method));
      expect(response.status, `${method} ${path}`).toBe(404);
    }
    expect(upstream).not.toHaveBeenCalled();
  });

  /**
   * A remote call as SvelteKit 3.1 hands it to `handle`: `request.url` is the endpoint, while
   * `event.url` and `event.route` come from the client's `x-sveltekit-pathname` header, and
   * `reroute` does not run.
   */
  function remoteCall(claimedPath: string, claimedRoute: string | null, method = "POST") {
    const event = requestEvent(WRAPPED, claimedPath, {}, claimedRoute);
    return Object.assign(event, {
      isRemoteRequest: true,
      request: new Request(`https://${WRAPPED}/_app/remote/abc123/markSetupComplete`, {
        method,
        headers: {
          "x-forwarded-host": WRAPPED,
          origin: `https://${WRAPPED}`,
          "x-sveltekit-pathname": claimedPath,
        },
      }),
    });
  }

  it("answers a remote call with an empty 404 whatever path its header claims", async () => {
    getStatus.mockResolvedValue(ready);
    for (const [path, route, method] of [
      [`/wrapped-link/${TOKEN}`, PAGE_ROUTE, "POST"],
      ["/_app/x", null, "POST"],
      [`/wrapped-link/${TOKEN}`, PAGE_ROUTE, "GET"],
    ] as const) {
      const page = vi.fn(() => new Response("ran"));
      const { response } = await run(remoteCall(path, route, method), page);
      expect(response.status, `${method} ${path}`).toBe(404);
      expect(await response.text(), `${method} ${path}`).toBe("");
      expect(page, `${method} ${path}`).not.toHaveBeenCalled();
    }
  });

  it("renders the same page whatever language and look the viewer's cookies and headers ask for", async () => {
    const viewer = { "nocturne-language": "fr", "nocturne-prefs": '{"colorScheme":"light"}' };
    const at = (host: string) => {
      const event = requestEvent(host, `/${TOKEN}`, viewer, PAGE_ROUTE);
      return Object.assign(event, {
        request: new Request(`https://${host}/${TOKEN}`, {
          headers: { "x-forwarded-host": host, "accept-language": "de" },
        }),
      });
    };
    const rendering = async (event: RequestEvent) => {
      const state = {
        tracing: { record_span: ({ fn }: { fn: (span: unknown) => unknown }) => fn({}) },
      };
      await withRequestStore({ event, state }, () =>
        handle({
          event,
          resolve: async (_event, opts) => {
            await opts?.transformPageChunk?.({ html: "<html>", done: true });
            return new Response("page");
          },
        })
      );
    };

    await rendering(at(WRAPPED));
    expect(renderedWith.locales).toEqual(["en"]);
    expect(renderedWith.rootClassCookies).toEqual([undefined]);
  });

  it("sets no cookie, whatever a handler or the page set", async () => {
    getStatus.mockResolvedValue(ready);
    const withCookie = () => {
      const response = new Response("page");
      response.headers.append("set-cookie", "nocturne-language=fr; Path=/");
      return response;
    };

    const wrapped = await run(requestEvent(WRAPPED, `/${TOKEN}`, signedIn, PAGE_ROUTE), withCookie);
    expect(wrapped.response.headers.has("set-cookie")).toBe(false);

    const app = await run(requestEvent(freshHost(), "/", signedIn), withCookie);
    expect(app.response.headers.get("set-cookie")).toContain("nocturne-language=fr");
  });

  it("marks its document, so the browser code that runs before any layout data writes no cookie", async () => {
    const rendered = async (event: RequestEvent) => {
      let html = "";
      const state = {
        tracing: { record_span: ({ fn }: { fn: (span: unknown) => unknown }) => fn({}) },
      };
      await withRequestStore({ event, state }, () =>
        handle({
          event,
          resolve: async (_event, opts) => {
            html =
              (await opts?.transformPageChunk?.({
                html: '<!doctype html><html lang="en" class="dark">',
                done: false,
              })) ?? "";
            html +=
              (await opts?.transformPageChunk?.({
                html: "<p>&lt;html data</p></html>",
                done: true,
              })) ?? "";
            return new Response("page");
          },
        })
      );
      return html;
    };

    expect(await rendered(requestEvent(WRAPPED, `/${TOKEN}`, {}, PAGE_ROUTE))).toBe(
      '<!doctype html><html data-wrapped-host lang="en" class="dark"><p>&lt;html data</p></html>'
    );
    getStatus.mockResolvedValue(ready);
    const app = await rendered(requestEvent(freshHost(), "/", signedIn));
    expect(app).toContain("<html ");
    expect(app).not.toContain("data-wrapped-host");
  });

  it("sends a page's modulepreloads after its content", async () => {
    getStatus.mockResolvedValue(ready);
    const event = requestEvent(freshHost(), "/", signedIn);
    const state = {
      tracing: { record_span: ({ fn }: { fn: (span: unknown) => unknown }) => fn({}) },
    };
    let html = "";
    await withRequestStore({ event, state }, () =>
      handle({
        event,
        resolve: async (_event, opts) => {
          html =
            (await opts?.transformPageChunk?.({
              html: '<html lang="en"><head><link href="./a.js" rel="modulepreload"></head><body><main>104</main><script>{__sveltekit_1 = {}}</script></body></html>',
              done: true,
            })) ?? "";
          return new Response("page");
        },
      })
    );

    expect(html).toContain('<main>104</main><link href="./a.js" rel="modulepreload"><script>');
  });

  it("writes the scripts of app.html's head into the page", async () => {
    getStatus.mockResolvedValue(ready);
    const event = requestEvent(freshHost(), "/", signedIn);
    const state = {
      tracing: { record_span: ({ fn }: { fn: (span: unknown) => unknown }) => fn({}) },
    };
    let html = "";
    await withRequestStore({ event, state }, () =>
      handle({
        event,
        resolve: async (_event, opts) => {
          html =
            (await opts?.transformPageChunk?.({
              html: '<html><head>%nocturne.theme% %nocturne.initialReads%<meta name="initial-reads"/></head></html>',
              done: true,
            })) ?? "";
          return new Response("page");
        },
      })
    );

    expect(html).not.toContain("%nocturne.");
    expect(html).toContain("window.__nocturneInitialReads =");
  });

  it("takes the token out of the URL on SvelteKit's root trace span", async () => {
    getStatus.mockResolvedValue(ready);
    const setAttribute = vi.fn();
    const event = Object.assign(requestEvent(WRAPPED, `/${TOKEN}/card.png`, {}, PAGE_ROUTE), {
      tracing: { enabled: true, root: { setAttribute }, current: { setAttribute } },
    });

    await run(event);

    expect(setAttribute).toHaveBeenCalledWith("http.url", `https://${WRAPPED}/{token}/card.png`);
    expect(JSON.stringify(setAttribute.mock.calls)).not.toContain(TOKEN);
  });

  it.each([
    ["/clock/face-secret-1", "/clock/{id}"],
    ["/clock/config/face-secret-1", "/clock/config/{id}"],
    ["/guest/guest-secret-1", "/guest/{code}"],
    ["/auth/handoff?code=guest-secret-1&next=%2F", "/auth/handoff?code={code}&next=%2F"],
    [
      "/auth/login?returnUrl=%2Fclock%2Fconfig%2Fface-secret-1",
      "/auth/login?returnUrl=%2Fclock%2Fconfig%2F%7Bid%7D",
    ],
    [
      "/_app/remote/abc/getInviteInfo?payload=c2VjcmV0LTE",
      "/_app/remote/abc/getInviteInfo?payload={payload}",
    ],
    ["/join?%E0=1&token=secret-1", "/join?%E0=1&token={token}"],
    ["/join?token=%E0secret-1", "/join?token={token}"],
  ])("takes the credential of %s out of the URL on the root trace span", async (path, redacted) => {
    getStatus.mockResolvedValue(ready);
    const setAttribute = vi.fn();
    const event = Object.assign(requestEvent(freshHost(), path, signedIn), {
      tracing: {
        enabled: true,
        root: { setAttribute },
        current: { setAttribute },
      },
    });

    await run(event);

    expect(setAttribute).toHaveBeenCalledWith("http.url", `https://${event.url.host}${redacted}`);
    expect(JSON.stringify(setAttribute.mock.calls)).not.toContain("secret-1");
  });

  it("serves a request with a malformed escape in its query and traces nothing for it", async () => {
    getStatus.mockResolvedValue(ready);
    const setAttribute = vi.fn();
    const event = Object.assign(requestEvent(freshHost(), "/dashboard?%E0=1", signedIn), {
      tracing: {
        enabled: true,
        root: { setAttribute },
        current: { setAttribute },
      },
    });

    const { response } = await run(event);

    expect(response.status).toBe(200);
    expect(setAttribute).not.toHaveBeenCalled();
  });

  it("serves the public route and the public prefix on no other host", async () => {
    getStatus.mockResolvedValue(ready);
    const page = await run(requestEvent(freshHost(), `/${TOKEN}`, signedIn, PAGE_ROUTE));
    expect(page.response.status).toBe(404);

    const share = await run(
      requestEvent(`${TOKEN}.share.nocturne.test`, `/api/v4/public/wrapped/${TOKEN}`, {}, null)
    );
    expect(share.response.status).toBe(404);
  });
});

describe("hooks: response headers", () => {
  it("puts the security headers on a page and on a redirect", async () => {
    getStatus.mockResolvedValue(ready);
    const page = await run(requestEvent(freshHost(), "/", signedIn));

    getStatus.mockRejectedValue({
      status: 503,
      response: JSON.stringify({ error: "recovery_mode_active", recoveryMode: true }),
    });
    const redirect = await run(requestEvent(freshHost(), "/", signedIn));

    for (const { response } of [page, redirect]) {
      expect(response.headers.get("X-Content-Type-Options")).toBe("nosniff");
      expect(response.headers.get("X-Frame-Options")).toBe("DENY");
    }
  });

  it("keeps SvelteKit's policy on a page beside the configured frame ancestors", async () => {
    getStatus.mockResolvedValue(ready);
    env.frameAncestors = "https://ha.example.com";
    onTestFinished(() => {
      env.frameAncestors = undefined;
    });
    const policy = "script-src 'self' 'nonce-abc'; report-uri /api/otel/errors";

    const { response } = await run(
      requestEvent(freshHost(), "/", signedIn),
      () => new Response("", { headers: { "Content-Security-Policy": policy } })
    );

    expect(response.headers.get("Content-Security-Policy")).toBe(
      `${policy}, frame-ancestors 'self' https://ha.example.com`
    );
  });

  it("only reports the policy of a page when the operator asks for it", async () => {
    getStatus.mockResolvedValue(ready);
    env.reportOnly = true;
    onTestFinished(() => {
      env.reportOnly = false;
    });

    const { response } = await run(
      requestEvent(freshHost(), "/", signedIn),
      () => new Response("", { headers: { "Content-Security-Policy": "script-src 'self'" } })
    );

    expect(response.headers.has("Content-Security-Policy")).toBe(false);
    expect(response.headers.get("Content-Security-Policy-Report-Only")).toBe("script-src 'self'");
  });

  it("names the stylesheets and fonts of a page in its Link header", async () => {
    getStatus.mockResolvedValue(ready);
    const html =
      '<head><link rel="modulepreload" href="./_app/immutable/chunks/a.js">' +
      '<link href="./_app/immutable/assets/0.A.css" rel="stylesheet"></head>';
    const { response } = await run(
      requestEvent(freshHost(), "/", signedIn),
      async (options) =>
        new Response(await options?.transformPageChunk?.({ html, done: true }), {
          headers: { "content-type": "text/html" },
        })
    );

    expect(response.headers.get("link")).toBe(
      '</_app/immutable/assets/0.A.css>; rel="preload"; as="style"'
    );
  });

  it("sends no Link header with a response that is not a page", async () => {
    getStatus.mockResolvedValue(ready);
    const { response } = await run(requestEvent(freshHost(), "/", signedIn), () =>
      Response.json({})
    );

    expect(response.headers.has("link")).toBe(false);
  });
});

describe("hooks: demo sign-in within the request", () => {
  const demoStatus = { status: "ok", tenantSlug: "demo", anonymousReadAccess: false, isDemo: true };
  const expires = "Wed, 28 Oct 2026 12:00:00 GMT";
  const apiSetCookies = [
    // The host-scoped expiry SetSessionCookies writes ahead of the domain-wide cookie.
    `${AUTH_COOKIE_NAMES.accessToken}=; expires=Thu, 01 Jan 1970 00:00:00 GMT; path=/`,
    `${AUTH_COOKIE_NAMES.accessToken}=minted-access; expires=${expires}; domain=.nocturne.test; path=/; secure; samesite=lax; httponly`,
    `${AUTH_COOKIE_NAMES.refreshToken}=minted-refresh; expires=${expires}; domain=.nocturne.test; path=/; secure; samesite=lax; httponly`,
    `IsAuthenticated=true; expires=${expires}; domain=.nocturne.test; path=/; secure; samesite=lax`,
  ];

  function minted(): Response {
    const headers = new Headers({ "content-type": "application/json" });
    for (const header of apiSetCookies) headers.append("set-cookie", header);
    return new Response(
      JSON.stringify({
        accessToken: "minted-access",
        refreshToken: "minted-refresh",
        expiresInSeconds: 3600,
      }),
      { status: 200, headers }
    );
  }

  function stubApi(answer: () => Response | Promise<Response>) {
    const apiFetch = vi.fn(async (_input: RequestInfo | URL, _init?: RequestInit) => answer());
    vi.stubGlobal("fetch", apiFetch);
    return apiFetch;
  }

  it("signs a demo visitor in and renders the page with no redirect", async () => {
    getStatus.mockResolvedValue(demoStatus);
    getSession.mockResolvedValue({ isAuthenticated: true, subjectId: "demo-member", name: "Demo" });
    const apiFetch = stubApi(minted);
    const event = requestEvent(freshHost(), "/reports");

    const { response } = await run(event);

    expect(response.status).toBe(200);
    expect(apiFetch).toHaveBeenCalledTimes(1);
    expect(String(apiFetch.mock.calls[0][0])).toBe(
      "http://api.test/api/v4/demo/session?format=json"
    );
    expect(event.locals.isAuthenticated).toBe(true);
    expect(event.locals.user?.subjectId).toBe("demo-member");
    // The session check and the request's API client both carry the minted session.
    expect(clientOptions.filter((o) => o?.accessToken === "minted-access")).toHaveLength(2);
    expect(clientOptions.filter((o) => o?.refreshToken === "minted-refresh")).toHaveLength(2);
  });

  it("forwards the session cookies the API set, attributes intact", async () => {
    getStatus.mockResolvedValue(demoStatus);
    stubApi(minted);

    const { response } = await run(requestEvent(freshHost(), "/"));

    const expiry = new Date(expires);
    expect(cookieWrites).toEqual([
      {
        name: AUTH_COOKIE_NAMES.accessToken,
        value: "minted-access",
        opts: {
          path: "/",
          httpOnly: true,
          secure: true,
          sameSite: "lax",
          expires: expiry,
          domain: ".nocturne.test",
        },
      },
      {
        name: AUTH_COOKIE_NAMES.refreshToken,
        value: "minted-refresh",
        opts: {
          path: "/",
          httpOnly: true,
          secure: true,
          sameSite: "lax",
          expires: expiry,
          domain: ".nocturne.test",
        },
      },
      {
        name: "IsAuthenticated",
        value: "true",
        opts: {
          path: "/",
          httpOnly: false,
          secure: true,
          sameSite: "lax",
          expires: expiry,
          domain: ".nocturne.test",
        },
      },
    ]);
    expect(response.headers.getSetCookie()).toContain(apiSetCookies[0]);
  });

  it("asks without the instance key, naming the visitor by their signed address", async () => {
    env.instanceKey = "instance-secret";
    getStatus.mockResolvedValue(demoStatus);
    const apiFetch = stubApi(minted);

    await run(requestEvent(freshHost(), "/"));

    const headers = new Headers(apiFetch.mock.calls[0][1]?.headers);
    expect(headers.has("X-Instance-Key")).toBe(false);
    expect(headers.has("Cookie")).toBe(false);
    expect(headers.get("X-Nocturne-Client-Ip")).toBe("127.0.0.1");
    expect(headers.get("X-Nocturne-Client-Ip-Signature")).toMatch(/^[0-9a-f]{64}$/);
  });

  it.each([
    ["the API refuses", () => new Response(null, { status: 404 })],
    ["the API cannot be reached", () => Promise.reject(new TypeError("fetch failed"))],
    ["the API answers without tokens", () => Response.json({})],
  ])("leaves the visitor signed out for the layout's redirect when %s", async (_case, answer) => {
    vi.spyOn(console, "error").mockImplementation(() => {});
    getStatus.mockResolvedValue(demoStatus);
    stubApi(answer);
    const event = requestEvent(freshHost(), "/");

    const { response } = await run(event);

    expect(response.status).toBe(200);
    expect(event.locals.isAuthenticated).toBe(false);
    expect(event.locals.mintedSession).toBeUndefined();
    expect(getSession).not.toHaveBeenCalled();
  });

  it("does not mint again once the redirect attempt has been spent", async () => {
    getStatus.mockResolvedValue(demoStatus);
    const apiFetch = stubApi(minted);

    await run(requestEvent(freshHost(), "/reports?__autologin=1"));

    expect(apiFetch).not.toHaveBeenCalled();
  });

  it.each([
    [
      "a tenant that is not a demo",
      { ...demoStatus, isDemo: false },
      "/(authenticated)",
      undefined,
    ],
    ["a page outside the signed-in app", demoStatus, "/(unauthenticated)/auth/login", undefined],
    ["dev auto-login", demoStatus, "/(authenticated)", "true"],
    ["a request with no matched route", demoStatus, null, undefined],
  ])("does not mint for %s", async (_case, status, routeId, devAutoLogin) => {
    env.devAutoLogin = devAutoLogin;
    getStatus.mockResolvedValue(status);
    const apiFetch = stubApi(minted);

    await run(requestEvent(freshHost(), "/", {}, routeId));

    expect(apiFetch).not.toHaveBeenCalled();
  });

  it("does not mint for a request that is not a GET", async () => {
    getStatus.mockResolvedValue(demoStatus);
    const apiFetch = stubApi(minted);
    const event = requestEvent(freshHost(), "/");
    const post = { ...event, request: new Request(event.request, { method: "POST" }) };

    await run(post);

    expect(apiFetch).not.toHaveBeenCalled();
  });

  it("leaves a visitor holding a guest session to it", async () => {
    getStatus.mockResolvedValue(demoStatus);
    getSession.mockResolvedValue({ isAuthenticated: false });
    const apiFetch = stubApi(minted);

    await run(requestEvent(freshHost(), "/", { [AUTH_COOKIE_NAMES.guestSession]: "guest" }));

    expect(apiFetch).not.toHaveBeenCalled();
  });
});

describe("hooks: handleError", () => {
  const event = {
    request: new Request("https://sleepy.nocturne.test/reports/agp"),
  } as unknown as RequestEvent;
  const quiet = () => {
    vi.spyOn(console, "error").mockImplementation(() => {});
    vi.spyOn(console, "log").mockImplementation(() => {});
  };
  afterEach(() => vi.restoreAllMocks());

  it("leaves an error(...) throw as the caller wrote it", async () => {
    const outcome = await handleError({
      kind: "app",
      error: { status: 409, message: "Already redeemed", issues: [] },
      event,
    });

    expect(outcome).toBeUndefined();
  });

  it("leaves a rejected remote argument to SvelteKit's own message", async () => {
    const outcome = await handleError({
      kind: "validation",
      error: { status: 400, message: "Bad Request" },
      issues: [],
      event,
    });

    expect(outcome).toBeUndefined();
  });

  it("keeps SvelteKit's message for its own errors and names the occurrence", async () => {
    quiet();
    const outcome = await handleError({
      kind: "framework",
      error: { status: 404, message: "Not Found" },
      event,
    });

    expect(outcome).toMatchObject({ message: "Not Found", errorId: expect.any(String) });
  });

  it("logs SvelteKit's own message without the credential in its path", async () => {
    quiet();
    await handleError({
      kind: "framework",
      error: { status: 404, message: "Not found: /clock/secret-1/typo" },
      event,
    });

    expect(console.error).toHaveBeenCalledWith(
      expect.stringMatching(/^Error ID: /),
      "Not found: /clock/{id}/typo"
    );
  });

  it("logs the address without the credential of a capability link", async () => {
    quiet();
    await handleError({
      kind: "unknown",
      error: new Error("boom"),
      event: {
        request: new Request("https://abc123.share.nocturne.test/join?token=secret-1"),
      } as unknown as RequestEvent,
    });

    expect(console.log).toHaveBeenCalledWith(
      "Error occurred during request: GET https://{token}.share.nocturne.test/join?token={token}"
    );
  });

  it("names an unexpected error and carries its message", async () => {
    quiet();
    const outcome = await handleError({ kind: "unknown", error: new Error("boom"), event });

    expect(outcome).toMatchObject({ message: "boom", errorId: expect.any(String) });
  });

  it("words a throw that is no Error, also where no language is set and every text is empty", async () => {
    remoteMessages.unexpectedError.mockReturnValueOnce("");
    quiet();
    const outcome = await handleError({ kind: "unknown", error: { odd: true }, event });

    expect(outcome).toMatchObject({ message: "Nocturne could not do this. Try again." });
  });
});

describe("hooks: the bot at server start", () => {
  it("starts the bot from init, outside any request", async () => {
    botStart.startBot.mockReset();

    await init();
    await vi.waitFor(() => expect(botStart.startBot).toHaveBeenCalledOnce());
  });

  it("does not wait for the bot, and survives one that cannot start", async () => {
    botStart.startBot.mockReset();
    botStart.startBot.mockImplementation(() => {
      throw new Error("no bot");
    });
    const warn = vi.spyOn(console, "warn").mockImplementation(() => {});

    await expect(Promise.resolve(init())).resolves.toBeUndefined();
    await vi.waitFor(() =>
      expect(warn).toHaveBeenCalledWith(expect.stringContaining("start it"), expect.any(Error))
    );
  });
});
