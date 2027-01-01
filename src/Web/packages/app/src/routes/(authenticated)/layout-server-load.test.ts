import { afterEach, describe, expect, it, vi } from "vitest";

const environment = vi.hoisted(() => ({ browser: false }));
vi.mock("$app/env", () => ({
  get browser() {
    return environment.browser;
  },
  building: false,
  dev: false,
}));
vi.mock("#lib/api/generated/dataOverviews.generated.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getAvailableYears: () => remoteQuery(() => ({ years: [2025] })),
    getYearSummary: () => remoteQuery(() => ({ dailySummary: { days: [] } })),
  };
});
vi.mock("#lib/api/generated/sleepReports.generated.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return { getSingleNightByDate: (date: string) => remoteQuery(() => ({ night: date })) };
});
import { isRedirect, type Cookies } from "@sveltejs/kit";
import { page } from "$app/state";
import { classifyHost, isTenantlessHost } from "#lib/server/tenantless-host.js";
import { openingKey, type PageOpening } from "#lib/reports/opening.js";
import { SHELL_DATA_KEY } from "#lib/constants/shell-data.js";
import { SHARE_UNAVAILABLE_PATH } from "#lib/share-host.js";
import { SHOWN_ADDRESS_HEADER } from "#lib/navigation/sign-in-address.js";
import { signInAddressForRequest } from "#lib/server/request-sign-in.js";
import { load } from "./+layout.server";
import { load as universalLoad } from "./+layout";

/**
 * The authenticated shell's loads (server, then universal), exercised end to end from a hostname
 * rather than through the host-classification helpers they depend on.
 *
 * Those helpers were unit-tested and correct while the shell still bounced every tenantless host to
 * /setup, because the redirect lived above the branch that reads them — a shape no test over
 * classifyHost/isTenantlessHost could see. These drive the load itself, one host situation per
 * test, and assert where the visitor ends up.
 */

type LoadEvent = Parameters<typeof load>[0];
type UniversalLoadEvent = Parameters<typeof universalLoad>[0];

const BASE = "nocturne.run";

interface Situation {
  /** The request host, classified with the real helpers to produce the layout's `tenantless`. */
  host: string;
  /** Whether the API auto-resolved a sole tenant behind the apex. */
  apexResolvesTenant?: boolean;
  /** Slugs the operator reserved for the dashboard (none by default). */
  dashboardSlugs?: string[];
  /** The /api/v4/status document; a number rejects with that HTTP status. */
  status:
    | {
        status?: string;
        tenantSlug?: string | null;
        anonymousReadAccess?: boolean;
        isDemo?: boolean;
        demoKind?: string;
      }
    | number;
  /** The passkey auth-status answer; a number rejects with that HTTP status. */
  authStatus: { onboardingCompleted?: boolean } | number;
  signedIn?: boolean;
  pathname?: string;
  /** The caller's effective permissions, as /api/v4/me/permissions reports them. */
  permissions?: string[];
  /** The cookies the browser presents on this host. */
  cookies?: Record<string, string>;
  /** What the backup sign-in prompt endpoint answers; a number rejects with that HTTP status. */
  backupSignInPrompt?: { show: boolean } | number;
  /** What the recovery email prompt endpoint answers; a number rejects with that HTTP status. */
  recoveryEmailPrompt?: { show: boolean; hasAddress?: boolean } | number;
  /** The caller's tenant memberships; a number rejects with that HTTP status. */
  myTenants?: { slug: string; displayName?: string }[] | number;
  /** The id of the requested route; the dashboard's when unset. */
  routeId?: string;
  params?: Record<string, string>;
  /** Whether the browser asks for the data alone, as a revalidation does. */
  isDataRequest?: boolean;
  /** What the browser says it shows, where that is not the requested address. */
  shownAddress?: string;
  /** Whether the hooks found a guest link this browser held that has ended. */
  guestLinkExpired?: boolean;
}

/** URL and route properties the load read outside `untrack`, which SvelteKit would re-run it on. */
let trackedUrlReads: string[] = [];
let backupSignInPromptReads = 0;
let myTenantsReachableOnly: (boolean | undefined)[] = [];
let apiCalls: string[] = [];

/** The invalidation keys the server load registered. */
let declaredDependencies: string[] = [];

function trackingUrl(href: string, routeId: string, params: Record<string, string>) {
  trackedUrlReads = [];
  let untracked = false;
  const tracked = <T extends object>(target: T): T =>
    new Proxy(target, {
      get(obj, prop) {
        if (!untracked) trackedUrlReads.push(String(prop));
        const value: unknown = Reflect.get(obj, prop, obj);
        return typeof value === "function" ? value.bind(obj) : value;
      },
    });
  const untrack = <T>(fn: () => T): T => {
    untracked = true;
    try {
      return fn();
    } finally {
      untracked = false;
    }
  };
  return {
    url: tracked(new URL(href)),
    route: tracked({ id: routeId }),
    params: tracked(params),
    untrack,
  };
}

async function runLoad(situation: Situation) {
  declaredDependencies = [];
  backupSignInPromptReads = 0;
  myTenantsReachableOnly = [];
  apiCalls = [];
  const { kind } = classifyHost(situation.host, BASE, situation.dashboardSlugs ?? []);
  const tenantless = isTenantlessHost(kind, situation.apexResolvesTenant ?? false);
  const shareHost = kind === "share";

  const jar = new Map(Object.entries(situation.cookies ?? {}));
  const cookies = {
    get: (name: string) => jar.get(name),
    set: () => {},
    delete: () => {},
  } as unknown as Cookies;

  // A share host is never authenticated whatever the browser presents: the auth handler leaves
  // its cookies unread (hooks.server.ts, authHandle), so the owner of the data behind the link
  // arrives on it as anonymously as a stranger does.
  const signedIn = !shareHost && (situation.signedIn ?? true);
  const pageUrl = `https://${situation.host}${situation.pathname ?? "/"}`;
  const request = new Request(pageUrl, {
    headers: situation.shownAddress ? { [SHOWN_ADDRESS_HEADER]: situation.shownAddress } : {},
  });
  const locals = {
    signInAddress: () =>
      signInAddressForRequest({
        url: new URL(pageUrl),
        request,
        isRemoteRequest: false,
        isDataRequest: situation.isDataRequest ?? false,
      }),
    isGuestSession: false,
    guestLinkExpired: situation.guestLinkExpired ?? false,
    isShareHost: shareHost,
    isAuthenticated: signedIn,
    user: signedIn ? { subjectId: "s1", name: "Sam" } : null,
    effectivePermissions: situation.permissions ?? ["*"],
    apiClient: {
      status: {
        getStatus: async () => {
          apiCalls.push("status");
          if (typeof situation.status === "number") throw { status: situation.status };
          return situation.status;
        },
      },
      backupSignInPrompt: {
        getBackupSignInPrompt: async () => {
          backupSignInPromptReads++;
          apiCalls.push("prompt");
          const answer = situation.backupSignInPrompt ?? { show: false };
          if (typeof answer === "number") throw { status: answer };
          return answer;
        },
      },
      recoveryEmailPrompt: {
        getRecoveryEmailPrompt: async () => {
          const answer = situation.recoveryEmailPrompt ?? { show: false };
          if (typeof answer === "number") throw { status: answer };
          return answer;
        },
      },
      myTenants: {
        getMyTenants: async (reachableOnly?: boolean) => {
          apiCalls.push("myTenants");
          const answer = situation.myTenants ?? [];
          if (typeof answer === "number") throw { status: answer };
          myTenantsReachableOnly.push(reachableOnly);
          return answer;
        },
      },
      patientTimezone: {
        getPatientTimezone: async () => {
          apiCalls.push("patientTimezone");
          return { timezone: "Pacific/Kiritimati" };
        },
      },
      passkey: {
        getAuthStatus: async () => {
          if (typeof situation.authStatus === "number") throw { status: situation.authStatus };
          return situation.authStatus;
        },
      },
    },
  };

  const { url, route, params, untrack } = trackingUrl(
    `https://${situation.host}${situation.pathname ?? "/"}`,
    situation.routeId ?? "/(authenticated)",
    situation.params ?? {}
  );
  const event = {
    locals,
    cookies,
    url,
    route,
    params,
    request,
    isDataRequest: situation.isDataRequest ?? false,
    untrack,
    depends: (key: string) => declaredDependencies.push(key),
    parent: async () => ({ tenantless }),
  };

  const data = await load(event as unknown as LoadEvent);
  return universalLoad({
    data,
    url: new URL(`https://${situation.host}${situation.pathname ?? "/"}`),
    parent: async () => ({ tenantless }),
  } as unknown as UniversalLoadEvent);
}

/** The page data the load returned, for situations that render rather than redirect. */
async function loadedData(situation: Situation): Promise<{
  canViewRealtimeData: boolean;
  opening: PageOpening | null;
  user: { name: string } | null;
  tenantTargets: { slug: string; displayName: string | null }[];
}> {
  return (await runLoad(situation)) as {
    canViewRealtimeData: boolean;
    opening: PageOpening | null;
    user: { name: string } | null;
    tenantTargets: { slug: string; displayName: string | null }[];
  };
}

/** The Location of the redirect the load threw, or null if it returned page data. */
async function redirectLocation(situation: Situation): Promise<string | null> {
  try {
    await runLoad(situation);
    return null;
  } catch (err) {
    if (isRedirect(err)) return err.location;
    throw err;
  }
}

/** What the load threw, or null if it returned page data. */
async function thrownBy(situation: Situation): Promise<unknown> {
  try {
    await runLoad(situation);
    return null;
  } catch (err) {
    return err;
  }
}

const GUEST_LINK_EXPIRED = {
  status: 401,
  body: { code: "guest_link_expired" },
};

/** A host that resolves no tenant: tenants exist, this host just names none of them. */
const populatedTenantless = {
  status: { status: "setup_required", tenantSlug: null },
  authStatus: 404,
} as const;

describe("(authenticated) layout load — where each host situation lands", () => {
  it("renders the dashboard on an apex with several tenants", async () => {
    // The API reports "setup_required" for any request that resolves no tenant, and a
    // multi-tenant apex resolves none. Redirecting on that alone put the fresh-install wizard
    // in front of a production deployment and the dashboard never rendered at all.
    await expect(redirectLocation({ host: BASE, ...populatedTenantless })).resolves.toBeNull();
  });

  it("renders the dashboard on a reserved dashboard slug", async () => {
    await expect(
      redirectLocation({
        host: `dashboard.${BASE}`,
        dashboardSlugs: ["dashboard"],
        // The apex behind it resolves a tenant; the reserved slug is the dashboard regardless.
        apexResolvesTenant: true,
        ...populatedTenantless,
      })
    ).resolves.toBeNull();
  });

  it("renders the tenant app on an apex that resolves its sole tenant", async () => {
    await expect(
      redirectLocation({
        host: BASE,
        apexResolvesTenant: true,
        status: { status: "ok", tenantSlug: "acme" },
        authStatus: { onboardingCompleted: true },
      })
    ).resolves.toBeNull();
  });

  it("still sends an apex with zero tenants to setup", async () => {
    // The one host situation that IS a fresh install. The API serves 503 setup_required when no
    // tenant exists anywhere, which is what separates it from the multi-tenant apex above.
    await expect(
      redirectLocation({
        host: BASE,
        status: { status: "setup_required", tenantSlug: null },
        authStatus: 503,
      })
    ).resolves.toBe("/setup");
  });

  it("still sends a tenant host awaiting first-run setup to setup", async () => {
    await expect(
      redirectLocation({
        host: `acme.${BASE}`,
        status: { status: "setup_required", tenantSlug: "acme" },
        authStatus: { onboardingCompleted: false },
      })
    ).resolves.toBe("/setup");
  });

  it("sends a signed-out visitor on a tenantless host to login, not to the wizard", async () => {
    await expect(
      redirectLocation({ host: BASE, signedIn: false, ...populatedTenantless })
    ).resolves.toBe("/auth/login?returnUrl=%2F");
  });

  it("bounces a tenant-scoped route on a tenantless host back to the overview", async () => {
    await expect(
      redirectLocation({
        host: BASE,
        pathname: "/settings/members",
        ...populatedTenantless,
      })
    ).resolves.toBe("/");
  });

  it("leaves a subject-scoped route alone on a tenantless host", async () => {
    await expect(
      redirectLocation({
        host: BASE,
        pathname: "/settings/account",
        ...populatedTenantless,
      })
    ).resolves.toBeNull();
  });

  it("sends a signed-out visitor to login before the tenantless route guard runs", async () => {
    // Order matters: the guard would otherwise swallow the returnUrl and drop the visitor on a
    // page they still cannot see.
    await expect(
      redirectLocation({
        host: BASE,
        signedIn: false,
        pathname: "/settings/account",
        ...populatedTenantless,
      })
    ).resolves.toBe("/auth/login?returnUrl=%2Fsettings%2Faccount");
  });
});

describe("(authenticated) layout load: the public share host", () => {
  const SHARE = `k7m2q9x4r3wt.share.${BASE}`;

  /** The tenant behind a live share link: set up, resolved, and granting anonymous read. */
  const sharedTenant = {
    status: { status: "ok", tenantSlug: "acme", anonymousReadAccess: true },
    authStatus: { onboardingCompleted: true },
  } as const;

  /** What the owner's browser carries on every host under the base domain after signing in. */
  const ownerSession = {
    IsAuthenticated: "true",
    nocturne_access_token: "owner-access",
    nocturne_refresh_token: "owner-refresh",
  };

  it("renders the shared view for a browser carrying the owner's session", async () => {
    await expect(
      redirectLocation({ host: SHARE, cookies: ownerSession, ...sharedTenant })
    ).resolves.toBeNull();
  });

  it("gives the owner's browser the same anonymous view a stranger's gets", async () => {
    const stranger = await loadedData({ host: SHARE, ...sharedTenant });
    const owner = await loadedData({ host: SHARE, cookies: ownerSession, ...sharedTenant });

    expect(owner).toEqual(stranger);
    expect(owner.user).toBeNull();
    expect(owner.canViewRealtimeData).toBe(true);
  });

  it("renders the shared view when the instance reports onboarding incomplete", async () => {
    // /setup is a sign-in destination for anyone without a session, so a share host sent there
    // lands on /auth/login by a longer road.
    await expect(
      redirectLocation({
        host: SHARE,
        cookies: ownerSession,
        status: { status: "ok", tenantSlug: "acme", anonymousReadAccess: true },
        authStatus: { onboardingCompleted: false },
      })
    ).resolves.toBeNull();
  });

  it("renders the shared view when the status document says setup_required", async () => {
    await expect(
      redirectLocation({
        host: SHARE,
        status: { status: "setup_required", tenantSlug: "acme", anonymousReadAccess: true },
        authStatus: { onboardingCompleted: true },
      })
    ).resolves.toBeNull();
  });

  it("tells a share host of a tenant that grants no anonymous read that the link is gone", async () => {
    // Sign-in is not an option the visitor has: the host holds no session, and the account the
    // login page would take belongs to a different host anyway.
    await expect(
      redirectLocation({
        host: SHARE,
        cookies: ownerSession,
        status: { status: "ok", tenantSlug: "acme", anonymousReadAccess: false },
        authStatus: { onboardingCompleted: true },
      })
    ).resolves.toBe(SHARE_UNAVAILABLE_PATH);
  });

  it("never serves the first-run wizard to a share host whose token resolves nothing", async () => {
    // A token the API cannot parse as one leaves the host resolving no tenant, and the status
    // endpoint reports "setup_required" for any request that resolves none — which put the
    // "WELCOME TO NOCTURNE" wizard in front of whoever held a rotated link.
    await expect(
      redirectLocation({
        host: SHARE,
        status: { status: "setup_required", tenantSlug: null, anonymousReadAccess: false },
        authStatus: 404,
      })
    ).resolves.toBe(SHARE_UNAVAILABLE_PATH);
  });

  it("does not claim a cause when the status call is what failed", async () => {
    // getRequestStatus swallows any failure to null, so a live link during an API blip is
    // indistinguishable here from one that was rotated. It lands on the same page, which is why
    // that page says the link is not working rather than that it was replaced — telling a viewer
    // to ask for a replacement would have the owner rotate, killing the link for everyone else.
    await expect(redirectLocation({ host: SHARE, status: 503, authStatus: 404 })).resolves.toBe(
      SHARE_UNAVAILABLE_PATH
    );
  });

  it("never serves the first-run wizard to a share host reporting onboarding incomplete", async () => {
    await expect(
      redirectLocation({
        host: SHARE,
        status: { status: "ok", tenantSlug: "acme", anonymousReadAccess: false },
        authStatus: { onboardingCompleted: false },
      })
    ).resolves.toBe(SHARE_UNAVAILABLE_PATH);
  });

  it("keeps the bare tenant host login-only even when the tenant shares publicly", async () => {
    await expect(
      redirectLocation({ host: `acme.${BASE}`, signedIn: false, ...sharedTenant })
    ).resolves.toBe("/auth/login?returnUrl=%2F");
  });

  it("renders the tenant app for the owner on the bare tenant host", async () => {
    await expect(
      redirectLocation({ host: `acme.${BASE}`, cookies: ownerSession, ...sharedTenant })
    ).resolves.toBeNull();
  });
});

describe("(authenticated) layout load — demo tenant sign-in", () => {
  const demo = {
    host: `demo.${BASE}`,
    status: { status: "ok", isDemo: true },
    authStatus: { onboardingCompleted: true },
    signedIn: false,
  } as const;

  it("sends a signed-out visitor straight to the demo session, not by way of the login page", async () => {
    await expect(redirectLocation({ ...demo, pathname: "/reports" })).resolves.toBe(
      "/api/v4/demo/session?redirect=%2Freports%3F__autologin%3D1"
    );
  });

  it("returns from the demo session to the address that the browser shows", async () => {
    await expect(
      redirectLocation({
        ...demo,
        pathname: "/reports?coach=tour",
        isDataRequest: true,
        shownAddress: "/reports",
      })
    ).resolves.toBe("/api/v4/demo/session?redirect=%2Freports%3F__autologin%3D1");
  });

  it("falls back to the login page once the one auto-login attempt has been spent", async () => {
    await expect(redirectLocation({ ...demo, pathname: "/reports?__autologin=1" })).resolves.toBe(
      "/auth/login?returnUrl=%2Freports%3F__autologin%3D1"
    );
  });

  it("signs a visitor in on the demo host", async () => {
    await expect(
      redirectLocation({ ...demo, status: { status: "ok", isDemo: true, demoKind: "host" } })
    ).resolves.toBe("/api/v4/demo/session?redirect=%2F%3F__autologin%3D1");
  });

  it("keeps a person of the demo clinic on the login page, where a session request is a 404", async () => {
    await expect(
      redirectLocation({ ...demo, status: { status: "ok", isDemo: true, demoKind: "person" } })
    ).resolves.toBe("/auth/login?returnUrl=%2F");
  });

  it("keeps a tenant that is not a demo on the login page", async () => {
    await expect(
      redirectLocation({ ...demo, status: { status: "ok", isDemo: false } })
    ).resolves.toBe("/auth/login?returnUrl=%2F");
  });

  it("tells a browser whose guest link has ended that it expired, rather than signing it in", async () => {
    await expect(thrownBy({ ...demo, guestLinkExpired: true })).resolves.toMatchObject(
      GUEST_LINK_EXPIRED
    );
  });

  it("tells a browser whose guest link has ended that it expired, rather than sending it to login", async () => {
    await expect(
      thrownBy({
        ...demo,
        status: { status: "ok", isDemo: false },
        guestLinkExpired: true,
      })
    ).resolves.toMatchObject(GUEST_LINK_EXPIRED);
  });
});

describe("(authenticated) layout load — realtime data", () => {
  it("withholds realtime data on a tenantless host from a platform admin holding *", async () => {
    // On a tenantless host /api/v4/me/permissions reports the raw JWT scopes, and a platform
    // admin's carry "*" — which reads as glucose access even though no tenant resolved. Left
    // ungated, that session opens a websocket that reconnects forever and bursts a day of
    // entries, devicestatus, profile and tracker reads against a host that answers 404.
    const data = await loadedData({ host: BASE, ...populatedTenantless });
    expect(data.canViewRealtimeData).toBe(false);
  });

  it("withholds realtime data on a reserved dashboard slug", async () => {
    const data = await loadedData({
      host: `dashboard.${BASE}`,
      dashboardSlugs: ["dashboard"],
      apexResolvesTenant: true,
      ...populatedTenantless,
    });
    expect(data.canViewRealtimeData).toBe(false);
  });

  it("enables realtime data on a tenant host for a caller with glucose read", async () => {
    const data = await loadedData({
      host: `acme.${BASE}`,
      permissions: ["glucose.read"],
      status: { status: "ok", tenantSlug: "acme" },
      authStatus: { onboardingCompleted: true },
    });
    expect(data.canViewRealtimeData).toBe(true);
  });

  it("withholds realtime data on a tenant host from a caller without glucose read", async () => {
    const data = await loadedData({
      host: `acme.${BASE}`,
      permissions: ["treatments.read"],
      status: { status: "ok", tenantSlug: "acme" },
      authStatus: { onboardingCompleted: true },
    });
    expect(data.canViewRealtimeData).toBe(false);
  });
});

describe("(authenticated) layout load — the onboarding core gate on the coach tours", () => {
  const onboardingComplete = async (situation: Situation) =>
    ((await runLoad(situation)) as { onboardingComplete: boolean }).onboardingComplete;

  it("opens once the tenant's core is confirmed complete", async () => {
    await expect(
      onboardingComplete({
        host: `acme.${BASE}`,
        status: { status: "ok", tenantSlug: "acme" },
        authStatus: { onboardingCompleted: true },
      })
    ).resolves.toBe(true);
  });

  it("stays shut on a share host, which never checks the core", async () => {
    await expect(
      onboardingComplete({
        host: `k7m2q9x4r3wt.share.${BASE}`,
        status: { status: "ok", tenantSlug: "acme", anonymousReadAccess: true },
        authStatus: { onboardingCompleted: true },
      })
    ).resolves.toBe(false);
  });
});

describe("(authenticated) layout load — the reads a page opens with", () => {
  const yearOverview = {
    host: `acme.${BASE}`,
    pathname: "/reports/year-overview",
    routeId: "/(authenticated)/reports/year-overview",
    status: { status: "ok", tenantSlug: "acme" },
    authStatus: { onboardingCompleted: true },
  };

  it("sends them with the document of the page", async () => {
    const { opening } = await loadedData(yearOverview);

    await expect(opening?.answers[openingKey("getAvailableYears")]).resolves.toEqual({
      years: [2025],
    });
    expect(trackedUrlReads).toEqual([]);
  });

  it("sends those of the day in the page's path, read untracked", async () => {
    const date = "2026-02-10";
    const { opening } = await loadedData({
      ...yearOverview,
      pathname: `/reports/sleep/${date}`,
      routeId: "/(authenticated)/reports/sleep/[date]",
      params: { date },
    });

    await expect(opening?.answers[openingKey("getSingleNightByDate", { date })]).resolves.toEqual({
      night: date,
    });
    expect(trackedUrlReads).toEqual([]);
  });

  it("sends none when the shell is read again", async () => {
    const { opening } = await loadedData({ ...yearOverview, isDataRequest: true });

    expect(opening).toBeNull();
  });
});

describe("(authenticated) layout load — client navigation", () => {
  it("reads the URL only untracked, so navigating does not re-run the server load", async () => {
    await loadedData({
      host: `acme.${BASE}`,
      pathname: "/reports",
      status: { status: "ok", tenantSlug: "acme" },
      authStatus: { onboardingCompleted: true },
    });
    expect(trackedUrlReads).toEqual([]);
  });

  it("reads the URL only untracked on the redirect to login", async () => {
    await expect(
      redirectLocation({
        host: `acme.${BASE}`,
        signedIn: false,
        pathname: "/reports?range=7d",
        status: { status: "ok", tenantSlug: "acme" },
        authStatus: { onboardingCompleted: true },
      })
    ).resolves.toBe("/auth/login?returnUrl=%2Freports%3Frange%3D7d");
    expect(trackedUrlReads).toEqual([]);
  });

  it("bounces a client navigation to a tenant-scoped route on a tenantless host", async () => {
    // The server load's data is reused across navigations, so the guard lives in the universal
    // load, which SvelteKit runs again whenever the pathname it reads changes.
    const navigate = async (pathname: string) =>
      universalLoad({
        data: { user: null },
        url: new URL(`https://${BASE}${pathname}`),
        parent: async () => ({ tenantless: true }),
      } as unknown as UniversalLoadEvent);

    await expect(navigate("/settings/account")).resolves.toEqual({ user: null });
    await expect(navigate("/reports")).rejects.toSatisfy(
      (err) => isRedirect(err) && err.location === "/"
    );
  });

  it("returns the server data unchanged on a tenant host", async () => {
    const data = { user: null, canViewRealtimeData: true };
    await expect(
      universalLoad({
        data,
        url: new URL(`https://acme.${BASE}/reports`),
        parent: async () => ({ tenantless: false }),
      } as unknown as UniversalLoadEvent)
    ).resolves.toBe(data);
  });
});

describe("(authenticated) layout load — revalidation", () => {
  it("registers the shell key, so invalidating it re-runs the load without a navigation", async () => {
    await loadedData({
      host: `acme.${BASE}`,
      status: { status: "ok", tenantSlug: "acme" },
      authStatus: { onboardingCompleted: true },
    });
    expect(declaredDependencies).toEqual([SHELL_DATA_KEY]);
  });

  it("registers the shell key before it redirects a visitor whose session has gone", async () => {
    await redirectLocation({
      host: `acme.${BASE}`,
      signedIn: false,
      status: { status: "ok", tenantSlug: "acme" },
      authStatus: { onboardingCompleted: true },
    });
    expect(declaredDependencies).toEqual([SHELL_DATA_KEY]);
  });
});

describe("(authenticated) layout load — a session that ended since the server load ran", () => {
  afterEach(() => {
    environment.browser = false;
    vi.unstubAllGlobals();
  });

  /** A client navigation on `host` with the server data the shell was rendered with. */
  function navigate({
    host = `acme.${BASE}`,
    cookie,
    data = { user: { subjectId: "s1", name: "Sam" }, isGuestSession: false },
    inBrowser = true,
  }: {
    host?: string;
    cookie: string;
    data?: Record<string, unknown>;
    inBrowser?: boolean;
  }) {
    environment.browser = inBrowser;
    vi.stubGlobal("document", { cookie });
    vi.stubGlobal("location", { hostname: host });
    return universalLoad({
      data,
      url: new URL(`https://${host}/reports?range=7d`),
      parent: async () => ({ tenantless: false }),
    } as unknown as UniversalLoadEvent);
  }

  async function locationOf(result: ReturnType<typeof navigate>): Promise<string | null> {
    try {
      await result;
      return null;
    } catch (err) {
      if (isRedirect(err)) return err.location;
      throw err;
    }
  }

  it("stays put while the browser holds the session marker", async () => {
    await expect(
      locationOf(navigate({ cookie: "nocturne-language=en; IsAuthenticated=true" }))
    ).resolves.toBeNull();
  });

  it("sends a member whose session marker is gone to login", async () => {
    await expect(locationOf(navigate({ cookie: "nocturne-language=en" }))).resolves.toBe(
      "/auth/login?returnUrl=%2Freports%3Frange%3D7d"
    );
  });

  it("returns to the address that is shown, without a parameter that the page dropped", async () => {
    page.url = new URL(`https://acme.${BASE}/reports?range=7d`);
    page.shallow = { params: null, route: null, url: new URL(`https://acme.${BASE}/reports`) };
    try {
      await expect(locationOf(navigate({ cookie: "" }))).resolves.toBe(
        "/auth/login?returnUrl=%2Freports"
      );
    } finally {
      page.url = new URL("http://localhost");
      page.shallow = null;
    }
  });

  it("does not take a similarly named cookie for the marker", async () => {
    await expect(
      locationOf(navigate({ cookie: "WasIsAuthenticated=true" }))
    ).resolves.not.toBeNull();
  });

  it("never checks on the server", async () => {
    await expect(locationOf(navigate({ cookie: "", inBrowser: false }))).resolves.toBeNull();
  });

  it("never checks for a guest session", async () => {
    await expect(
      locationOf(
        navigate({
          cookie: "",
          data: { user: { subjectId: "g1", name: "Guest" }, isGuestSession: true },
        })
      )
    ).resolves.toBeNull();
  });

  /** Server data for a guest link that expires `offsetMs` from now. */
  const guestExpiringIn = (offsetMs: number) => ({
    user: { subjectId: "g1", name: "Guest" },
    isGuestSession: true,
    guestExpiresAt: new Date(Date.now() + offsetMs).toISOString(),
  });

  it("keeps a guest whose link has not expired", async () => {
    await expect(
      locationOf(navigate({ cookie: "", data: guestExpiringIn(60_000) }))
    ).resolves.toBeNull();
  });

  it("tells a guest whose link has expired that it expired, rather than sending it to login", async () => {
    await expect(navigate({ cookie: "", data: guestExpiringIn(-60_000) })).rejects.toMatchObject({
      status: 401,
      body: { code: "guest_link_expired" },
    });
  });

  it("never checks a guest's expiry on the server", async () => {
    await expect(
      locationOf(navigate({ cookie: "", data: guestExpiringIn(-60_000), inBrowser: false }))
    ).resolves.toBeNull();
  });

  it("never checks on the share host", async () => {
    await expect(
      locationOf(navigate({ cookie: "", host: `k7m2q9x4r3wt.share.${BASE}` }))
    ).resolves.toBeNull();
  });

  it("never checks for a signed-out viewer", async () => {
    await expect(
      locationOf(navigate({ cookie: "", data: { user: null, isGuestSession: false } }))
    ).resolves.toBeNull();
  });
});

describe("(authenticated) layout load: backup sign-in prompt", () => {
  const tenant = {
    status: { status: "ok", tenantSlug: "sam" },
    authStatus: { onboardingCompleted: true },
  };

  it("hands the backend's answer to the layout so the prompt renders on the server", async () => {
    const data = await runLoad({
      host: `sam.${BASE}`,
      ...tenant,
      backupSignInPrompt: { show: true },
    });

    expect(data).toMatchObject({ showBackupSignInPrompt: true });
    expect(backupSignInPromptReads).toBe(1);
  });

  it("starts the read with the status call rather than after it", async () => {
    await runLoad({ host: `sam.${BASE}`, ...tenant, backupSignInPrompt: { show: true } });

    expect(apiCalls.slice(0, 4).sort()).toEqual([
      "myTenants",
      "patientTimezone",
      "prompt",
      "status",
    ]);
  });

  it("hides the prompt rather than failing the shell when the read fails", async () => {
    vi.spyOn(console, "error").mockImplementation(() => {});

    const data = await runLoad({ host: `sam.${BASE}`, ...tenant, backupSignInPrompt: 500 });

    expect(data).toMatchObject({ showBackupSignInPrompt: false });
  });

  it("does not ask for a share visitor, who has no account", async () => {
    const data = await runLoad({
      host: `k7m2q9x4r3wt.share.${BASE}`,
      status: { status: "ok", tenantSlug: "acme", anonymousReadAccess: true },
      authStatus: { onboardingCompleted: true },
      backupSignInPrompt: { show: true },
    });

    expect(data).toMatchObject({ showBackupSignInPrompt: false });
    expect(backupSignInPromptReads).toBe(0);
  });
});

describe("(authenticated) layout load: recovery email reminder", () => {
  const tenant = {
    status: { status: "ok", tenantSlug: "sam" },
    authStatus: { onboardingCompleted: true },
  };

  it("hands the backend's answer to the layout", async () => {
    const data = await runLoad({
      host: `sam.${BASE}`,
      ...tenant,
      recoveryEmailPrompt: { show: true, hasAddress: true },
    });

    expect(data).toMatchObject({ showRecoveryEmailPrompt: true, recoveryEmailHasAddress: true });
  });

  it("waits for the backup sign-in prompt so one banner shows", async () => {
    const data = await runLoad({
      host: `sam.${BASE}`,
      ...tenant,
      backupSignInPrompt: { show: true },
      recoveryEmailPrompt: { show: true },
    });

    expect(data).toMatchObject({ showBackupSignInPrompt: true, showRecoveryEmailPrompt: false });
  });

  it("hides the reminder rather than failing the shell when the read fails", async () => {
    vi.spyOn(console, "error").mockImplementation(() => {});

    const data = await runLoad({ host: `sam.${BASE}`, ...tenant, recoveryEmailPrompt: 500 });

    expect(data).toMatchObject({ showRecoveryEmailPrompt: false });
  });
});

describe("(authenticated) layout load: the tenant switcher targets", () => {
  const tenantHost = {
    host: `acme.${BASE}`,
    status: { status: "ok", tenantSlug: "acme" },
    authStatus: { onboardingCompleted: true },
  } as const;

  it("offers the tenants the API says a member can reach", async () => {
    const data = await loadedData({
      ...tenantHost,
      myTenants: [{ slug: "acme", displayName: "Acme" }, { slug: "bravo" }],
    });

    expect(data.tenantTargets).toEqual([
      { slug: "acme", displayName: "Acme" },
      { slug: "bravo", displayName: null },
    ]);
    expect(myTenantsReachableOnly).toEqual([true]);
  });

  it("reads no memberships for a signed-out visitor", async () => {
    const data = await loadedData({
      host: `k7m2q9x4r3wt.share.${BASE}`,
      status: { status: "ok", tenantSlug: "acme", anonymousReadAccess: true },
      authStatus: { onboardingCompleted: true },
      myTenants: [{ slug: "acme" }, { slug: "bravo" }],
    });

    expect(data.tenantTargets).toEqual([]);
    expect(apiCalls).not.toContain("myTenants");
  });

  it("offers none rather than failing the shell when the read fails", async () => {
    const data = await loadedData({ ...tenantHost, myTenants: 500 });

    expect(data.tenantTargets).toEqual([]);
  });
});

describe("(authenticated) layout load: the sidebar's open state", () => {
  const tenant = {
    host: `sam.${BASE}`,
    status: { status: "ok", tenantSlug: "sam" },
    authStatus: { onboardingCompleted: true },
  } as const;

  it("opens the sidebar for a browser that never collapsed it", async () => {
    const data = await runLoad(tenant);

    expect(data).toMatchObject({ sidebarOpen: true });
  });

  it("keeps the sidebar collapsed for a browser that collapsed it", async () => {
    const data = await runLoad({ ...tenant, cookies: { "sidebar:state": "false" } });

    expect(data).toMatchObject({ sidebarOpen: false });
  });

  it("opens the sidebar for a browser that reopened it", async () => {
    const data = await runLoad({ ...tenant, cookies: { "sidebar:state": "true" } });

    expect(data).toMatchObject({ sidebarOpen: true });
  });
});

describe("(authenticated) layout load — the zone reports cut their days on", () => {
  it("is the patient's, for the page's own range", async () => {
    const data = (await runLoad({
      host: `acme.${BASE}`,
      status: { status: "ok", tenantSlug: "acme" },
      authStatus: { onboardingCompleted: true },
    })) as { reportTimeZone: string | null };

    expect(data.reportTimeZone).toBe("Pacific/Kiritimati");
  });

  it("is not asked for on a host with no patient behind it", async () => {
    await runLoad({ host: BASE, ...populatedTenantless });

    expect(apiCalls).not.toContain("patientTimezone");
  });
});
