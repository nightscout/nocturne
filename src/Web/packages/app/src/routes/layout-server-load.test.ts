import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { Cookies } from "@sveltejs/kit";
import type {
  PendingIdentityLinkDto,
  RegionEnergyUnit,
  UserDisplayPreferences,
} from "#lib/api/index.js";
import { servedRegionEnergyUnits } from "#lib/test-fixtures/served-region-energy-units.js";
import { SHELL_DATA_KEY } from "#lib/constants/shell-data.js";
import {
  PREFS_COOKIE_NAME,
  UNITS_COOKIE_NAME,
  colorTheme,
  glucoseUnits,
} from "#lib/stores/appearance-store.svelte.js";
import { AUTH_COOKIE_NAMES } from "#lib/config/auth-cookies.js";
import { applySecurityHeaders } from "#lib/server/security-headers.js";
import { load } from "./+layout.server";

/**
 * The root layout's load, exercised for the two decisions it makes on its own: which viewers get
 * their granted scopes resolved, and which saved preferences the page is drawn with. The UI offers
 * surfaces from those scopes, so a viewer resolved to nothing silently loses navigation while every
 * unit test around the filters stays green; and a share or guest viewer left without the owner's
 * preferences reads their glucose in units the owner never chose.
 */

type LoadEvent = Parameters<typeof load>[0];

interface Situation {
  tenantDefaultUnits?: string;
  host: string;
  pathname?: string;
  proto?: "http" | "https";
  /** Scopes the API reports for the caller; a thrown value stands for a refused call. */
  reported?: string[] | Error;
  /** Whether the API reports the caller as limited to the last 24 hours. */
  reportedLimit?: boolean;
  /** Scopes the auth handler already resolved, for a signed-in member. */
  resolved?: string[];
  /** The history limit the auth handler already resolved, for a signed-in member. */
  resolvedLimit?: boolean;
  isShareHost?: boolean;
  isGuestSession?: boolean;
  /** The tenant owner's presentation settings; a thrown value stands for a refused call. */
  ownerAppearance?: UserDisplayPreferences | Error;
  /** A signed-in member's own saved preferences. */
  memberPreferences?: UserDisplayPreferences;
  /** The data source names the API serves; a thrown value stands for a refused call. */
  dataSourceLabels?: { id: string; brandName: string }[] | Error;
  /** The energy units the API serves for the regions; a thrown value stands for a refused call. */
  regionEnergyUnits?: RegionEnergyUnit[] | Error;
  /** What the viewer's own `nocturne-prefs` cookie holds. It spans every tenant on the base domain. */
  prefsCookie?: UserDisplayPreferences;
  /** The units this device chose on the requested host, the only units cookie that host is sent. */
  unitsCookie?: string;
  /** The identity offer the browser holds, by the cookie name it has. */
  identityOfferCookie?: string;
  /** What the API says of that offer; a thrown value stands for a failed call. */
  identityOffer?: PendingIdentityLinkDto | Error;
}

/** The page data the load returned. */
type LoadedData = {
  effectivePermissions: string[];
  limitTo24Hours: boolean;
  displayPreferences: UserDisplayPreferences[];
  serverPreferences: UserDisplayPreferences | null;
  tenantPreferences: UserDisplayPreferences | null;
  hasAccount: boolean;
  dataSourceLabels: { id: string; brandName: string }[];
  regionEnergyUnits: RegionEnergyUnit[] | null;
  identityOffer: PendingIdentityLinkDto | null;
};

function runLoad(situation: Situation) {
  const getMyPermissions = vi.fn(async () => {
    if (situation.reported instanceof Error) throw situation.reported;
    return { scopes: situation.reported ?? [], limitTo24Hours: situation.reportedLimit ?? false };
  });
  const getTenantAppearance = vi.fn(async () => {
    if (situation.ownerAppearance instanceof Error) throw situation.ownerAppearance;
    return situation.ownerAppearance ?? {};
  });

  const getDataSourceLabels = vi.fn(async () => {
    if (situation.dataSourceLabels instanceof Error) throw situation.dataSourceLabels;
    return situation.dataSourceLabels ?? [];
  });

  const getDisplayPreferenceOptions = vi.fn(async () => {
    if (situation.regionEnergyUnits instanceof Error) throw situation.regionEnergyUnits;
    return { regionEnergyUnits: situation.regionEnergyUnits };
  });

  const getIdentityOffer = vi.fn(async () => {
    if (situation.identityOffer instanceof Error) throw situation.identityOffer;
    return { offer: situation.identityOffer };
  });

  const locals = {
    user: situation.memberPreferences
      ? {
          preferences: situation.memberPreferences,
          defaultGlucoseUnits: situation.tenantDefaultUnits,
        }
      : situation.isGuestSession
        ? { subjectId: "guest", name: "Guest" }
        : null,
    isAuthenticated: situation.memberPreferences !== undefined || situation.isGuestSession === true,
    isPlatformAdmin: false,
    isShareHost: situation.isShareHost ?? false,
    isGuestSession: situation.isGuestSession ?? false,
    effectivePermissions: situation.resolved,
    limitTo24Hours: situation.resolvedLimit,
    apiClient: {
      status: { getStatus: async () => ({ tenantSlug: null }) },
      myPermissions: { getMyPermissions },
      tenantAppearance: { getTenantAppearance },
      dataSourceLabels: { getDataSourceLabels },
      metadata: { getDisplayPreferenceOptions },
      pendingIdentityLink: { get: getIdentityOffer },
    },
  };

  const cookies = {
    get: (name: string) => {
      if (name === PREFS_COOKIE_NAME && situation.prefsCookie)
        return encodeURIComponent(JSON.stringify(situation.prefsCookie));
      if (name === UNITS_COOKIE_NAME) return situation.unitsCookie;
      if (name === situation.identityOfferCookie) return "offer";
      return undefined;
    },
  } as unknown as Cookies;

  const depends = vi.fn();
  const url = `${situation.proto ?? "https"}://${situation.host}${situation.pathname ?? "/"}`;
  const event = {
    locals,
    cookies,
    depends,
    url: new URL(url),
    untrack: <T>(read: () => T) => read(),
    request: new Request(url, { headers: { host: situation.host } }),
  };

  const data = load(event as unknown as LoadEvent) as unknown as Promise<LoadedData>;
  return {
    data,
    getMyPermissions,
    getTenantAppearance,
    getDataSourceLabels,
    getDisplayPreferenceOptions,
    depends,
    getIdentityOffer,
  };
}

async function permissions(situation: Situation): Promise<string[]> {
  return (await runLoad(situation).data).effectivePermissions;
}

/** An address that the page file answers, with every parameter given the value `x`. */
function pathOfPage(file: string): string {
  const segments = file
    .split("/")
    .slice(1, -1)
    .filter((segment) => !/^\(.*\)$/.test(segment))
    .map((segment) => segment.replace(/\[+[^\]]+\]+/g, "x"));
  return `/${segments.join("/")}`;
}

const SHARE_HOST = "k7m2q9x4r3wt.share.nocturne.run";
const TENANT_HOST = "rhys.nocturne.run";

describe("root layout load", () => {
  beforeEach(() => {
    process.env.BASE_DOMAIN = "nocturne.run";
  });
  afterEach(() => {
    delete process.env.BASE_DOMAIN;
  });

  it("registers the shell key, so a revalidation re-reads the grant and the viewer", async () => {
    const { data, depends } = runLoad({
      host: TENANT_HOST,
      resolved: ["*"],
      memberPreferences: {},
    });
    await data;
    expect(depends).toHaveBeenCalledExactlyOnceWith(SHELL_DATA_KEY);
  });

  it("resolves a public share's own grant, which no auth handler resolved for it", async () => {
    await expect(
      permissions({
        host: SHARE_HOST,
        isShareHost: true,
        reported: ["glucose.read", "reports.read"],
      })
    ).resolves.toEqual(["glucose.read", "reports.read"]);
  });

  it("takes a guest link's grant from the session read that signed it in", async () => {
    await expect(
      permissions({
        host: TENANT_HOST,
        isGuestSession: true,
        resolved: ["glucose.read"],
      })
    ).resolves.toEqual(["glucose.read"]);
  });

  it("leaves a share with nothing when the call is refused", async () => {
    await expect(
      permissions({
        host: SHARE_HOST,
        isShareHost: true,
        reported: new Error("403"),
      })
    ).resolves.toEqual([]);
  });

  it("keeps the grant the auth handler already resolved for a member", async () => {
    const { data, getMyPermissions } = runLoad({
      host: TENANT_HOST,
      resolved: ["*"],
      reported: ["glucose.read"],
    });

    await expect(data).resolves.toMatchObject({ effectivePermissions: ["*"] });
    expect(getMyPermissions).not.toHaveBeenCalled();
  });

  it("asks nothing on behalf of an unresolved anonymous visitor", async () => {
    const { data, getMyPermissions } = runLoad({
      host: TENANT_HOST,
      reported: ["glucose.read"],
    });

    await expect(data).resolves.toMatchObject({ effectivePermissions: [] });
    expect(getMyPermissions).not.toHaveBeenCalled();
  });

  it.each([
    ["https", AUTH_COOKIE_NAMES.pendingIdentityLink],
    ["http", AUTH_COOKIE_NAMES.pendingIdentityLinkHttp],
  ] as const)(
    "carries the identity offered over %s under %s, as much of it as the API lets this viewer read",
    async (proto, identityOfferCookie) => {
      const { data } = runLoad({
        host: TENANT_HOST,
        proto,
        identityOfferCookie,
        identityOffer: { providerName: "GitHub" },
      });

      await expect(data).resolves.toMatchObject({ identityOffer: { providerName: "GitHub" } });
    }
  );

  it("reads no offer from the plain cookie name over HTTPS", async () => {
    const { data, getIdentityOffer } = runLoad({
      host: TENANT_HOST,
      identityOfferCookie: AUTH_COOKIE_NAMES.pendingIdentityLinkHttp,
      identityOffer: { providerName: "GitHub" },
    });

    await expect(data).resolves.toMatchObject({ identityOffer: null });
    expect(getIdentityOffer).not.toHaveBeenCalled();
  });

  it("carries the identity offer on no page that any site may frame", async () => {
    const pages = Object.keys(import.meta.glob("./**/+page*.svelte")).map(pathOfPage);
    expect(pages.length).toBeGreaterThan(50);

    const frameable: string[] = [];
    for (const pathname of pages) {
      const headers = new Headers();
      applySecurityHeaders(headers, { isShareHost: false, pathname });
      const { data, getIdentityOffer } = runLoad({
        host: TENANT_HOST,
        pathname,
        memberPreferences: {},
        identityOfferCookie: AUTH_COOKIE_NAMES.pendingIdentityLink,
        identityOffer: { providerName: "GitHub", question: { offerId: "offer-1" } },
      });
      const asks = (await data).identityOffer !== null;

      if (headers.has("X-Frame-Options")) {
        expect(asks, pathname).toBe(true);
      } else {
        frameable.push(pathname);
        expect(asks, pathname).toBe(false);
        expect(getIdentityOffer, pathname).not.toHaveBeenCalled();
      }
    }
    expect(frameable).toEqual(["/clock/x"]);
  });

  it("asks about no offer when the browser holds none", async () => {
    const { data, getIdentityOffer } = runLoad({ host: TENANT_HOST, memberPreferences: {} });

    await expect(data).resolves.toMatchObject({ identityOffer: null });
    expect(getIdentityOffer).not.toHaveBeenCalled();
  });

  it("loads the page without the offer when the API cannot be asked", async () => {
    const { data } = runLoad({
      host: TENANT_HOST,
      identityOfferCookie: AUTH_COOKIE_NAMES.pendingIdentityLink,
      identityOffer: new Error("down"),
    });

    await expect(data).resolves.toMatchObject({ identityOffer: null });
  });

  it("carries a share's 24-hour limit, which the API decides", async () => {
    const { data } = runLoad({
      host: SHARE_HOST,
      isShareHost: true,
      reported: ["glucose.read"],
      reportedLimit: true,
    });

    await expect(data).resolves.toMatchObject({ limitTo24Hours: true });
  });

  it("carries the 24-hour limit the auth handler resolved for a member", async () => {
    const { data } = runLoad({
      host: TENANT_HOST,
      resolved: ["glucose.read"],
      resolvedLimit: true,
    });

    await expect(data).resolves.toMatchObject({ limitTo24Hours: true });
  });

  it("does not limit a viewer the API reports as unlimited", async () => {
    const { data } = runLoad({
      host: SHARE_HOST,
      isShareHost: true,
      reported: ["glucose.read"],
      reportedLimit: false,
    });

    await expect(data).resolves.toMatchObject({ limitTo24Hours: false });
  });

  it("draws a share host with the link owner's units and clock", async () => {
    const { data } = runLoad({
      host: SHARE_HOST,
      isShareHost: true,
      ownerAppearance: { glucoseUnits: "mmol", timeFormat: "24", colorTheme: "trio" },
    });

    const loaded = await data;
    expect(loaded.displayPreferences[0]).toMatchObject({
      glucoseUnits: "mmol",
      timeFormat: "24",
      colorTheme: "trio",
    });
    // The client hydrates from this, so SSR and the browser have to agree on one source.
    expect(loaded.serverPreferences).toMatchObject({ glucoseUnits: "mmol" });
  });

  it("leaves a share on the frontend defaults when the appearance call is refused", async () => {
    const { data } = runLoad({
      host: SHARE_HOST,
      isShareHost: true,
      ownerAppearance: new Error("404"),
    });

    const loaded = await data;
    expect(loaded.displayPreferences).toEqual([]);
    expect(loaded.serverPreferences).toBeNull();
  });

  it("keeps the owner's choices over a share viewer's own cookie", async () => {
    const { data } = runLoad({
      host: SHARE_HOST,
      isShareHost: true,
      ownerAppearance: { glucoseUnits: "mmol" },
      prefsCookie: { glucoseUnits: "mg/dl", timeFormat: "24" },
    });

    const loaded = await data;
    expect(loaded.displayPreferences).toEqual([{ glucoseUnits: "mmol" }]);
  });

  it("draws a field the share owner left unset with the default, not the viewer's cookie", async () => {
    const { data } = runLoad({
      host: SHARE_HOST,
      isShareHost: true,
      ownerAppearance: { colorTheme: "trio" },
      prefsCookie: { glucoseUnits: "mmol" },
    });

    const loaded = await data;
    expect(loaded.displayPreferences).toEqual([{ colorTheme: "trio" }]);
  });

  it("draws a guest with the tenant owner's units and clock when the guest set none", async () => {
    const { data, getTenantAppearance } = runLoad({
      host: TENANT_HOST,
      isGuestSession: true,
      ownerAppearance: { glucoseUnits: "mmol", timeFormat: "24" },
    });

    const loaded = await data;
    expect(getTenantAppearance).toHaveBeenCalledOnce();
    expect(loaded.displayPreferences).toEqual([{ glucoseUnits: "mmol", timeFormat: "24" }]);
    // Not the guest's own, so the client must not reconcile it over the guest's cookie.
    expect(loaded.serverPreferences).toBeNull();
    expect(loaded.tenantPreferences).toEqual({ glucoseUnits: "mmol", timeFormat: "24" });
  });

  it("lets a guest's own cookie win over the tenant owner's presentation, field by field", async () => {
    const { data } = runLoad({
      host: TENANT_HOST,
      isGuestSession: true,
      ownerAppearance: { glucoseUnits: "mmol", timeFormat: "24" },
      prefsCookie: { colorTheme: "trio" },
      unitsCookie: "mg/dl",
    });

    const loaded = await data;
    expect(loaded.displayPreferences).toEqual([
      { colorTheme: "trio", glucoseUnits: "mg/dl" },
      { glucoseUnits: "mmol", timeFormat: "24" },
    ]);
  });

  it("leaves a guest on the frontend defaults when the appearance call is refused", async () => {
    const { data } = runLoad({
      host: TENANT_HOST,
      isGuestSession: true,
      ownerAppearance: new Error("404"),
    });

    const loaded = await data;
    expect(loaded.displayPreferences).toEqual([]);
    expect(loaded.tenantPreferences).toBeNull();
  });

  it("never asks for the owner's appearance on behalf of a signed-in member", async () => {
    const { data, getTenantAppearance } = runLoad({
      host: TENANT_HOST,
      memberPreferences: { glucoseUnits: "mg/dl" },
    });

    await expect(data).resolves.toMatchObject({
      serverPreferences: { glucoseUnits: "mg/dl" },
    });
    expect(getTenantAppearance).not.toHaveBeenCalled();
  });

  // The tenant default renders a member's units until they choose, but only beneath anything
  // they saved, and it is never reported back as their own server preferences.
  it("renders a member with the tenant default units beneath their own", async () => {
    const { data } = runLoad({
      host: TENANT_HOST,
      memberPreferences: { timeFormat: "24" },
      tenantDefaultUnits: "mmol",
    });

    const loaded = await data;
    expect(loaded.displayPreferences).toEqual([{ timeFormat: "24" }, { glucoseUnits: "mmol" }]);
    expect(loaded.serverPreferences).toEqual({ timeFormat: "24" });
  });

  // A device shared across tenants carries the base-domain cookie onto every one, so units chosen
  // on another tenant must not hide this tenant's default.
  it("renders a new member with the tenant default, not units this device chose on another tenant", async () => {
    const { data } = runLoad({
      host: TENANT_HOST,
      memberPreferences: {},
      tenantDefaultUnits: "mmol",
      prefsCookie: { glucoseUnits: "mg/dl", colorTheme: "trio" },
    });

    const { displayPreferences } = await data;
    expect(glucoseUnits.resolve(displayPreferences)).toBe("mmol");
    expect(colorTheme.resolve(displayPreferences)).toBe("trio");
  });

  it("renders a member with the units this device chose on this tenant over its default", async () => {
    const { data } = runLoad({
      host: TENANT_HOST,
      memberPreferences: {},
      tenantDefaultUnits: "mmol",
      unitsCookie: "mg/dl",
    });

    const { displayPreferences } = await data;
    expect(glucoseUnits.resolve(displayPreferences)).toBe("mg/dl");
  });

  it("asks for no owner's appearance on behalf of an anonymous tenant-host visitor, who can read no data", async () => {
    const { data, getTenantAppearance } = runLoad({
      host: TENANT_HOST,
      ownerAppearance: { glucoseUnits: "mmol" },
    });

    await expect(data).resolves.toMatchObject({ serverPreferences: null });
    expect(getTenantAppearance).not.toHaveBeenCalled();
  });

  describe("the data source names", () => {
    const labels = [{ id: "xdrip", brandName: "xDrip+" }];

    it.each([
      [
        "a signed-in member",
        { host: TENANT_HOST, memberPreferences: {}, dataSourceLabels: labels },
      ],
      [
        "a share viewer",
        { host: SHARE_HOST, isShareHost: true, resolved: [], dataSourceLabels: labels },
      ],
    ] as [string, Situation][])("serves them to %s, in one request", async (_, situation) => {
      const { data, getDataSourceLabels } = runLoad(situation);

      await expect(data).resolves.toMatchObject({ dataSourceLabels: labels });
      expect(getDataSourceLabels).toHaveBeenCalledTimes(1);
    });

    it("asks for none on behalf of a visitor with no session who is not on a share", async () => {
      const { data, getDataSourceLabels } = runLoad({
        host: TENANT_HOST,
        dataSourceLabels: labels,
      });

      await expect(data).resolves.toMatchObject({ dataSourceLabels: [] });
      expect(getDataSourceLabels).not.toHaveBeenCalled();
    });

    it("leaves the page standing when the call is refused", async () => {
      const { data } = runLoad({
        host: TENANT_HOST,
        memberPreferences: {},
        dataSourceLabels: new Error("500"),
      });

      await expect(data).resolves.toMatchObject({ dataSourceLabels: [] });
    });
  });

  describe("the energy units of the regions", () => {
    it.each([
      ["a signed-in member", { host: TENANT_HOST, memberPreferences: {} }],
      ["a guest", { host: TENANT_HOST, isGuestSession: true }],
      ["a share viewer", { host: SHARE_HOST, isShareHost: true, resolved: [] }],
    ] as [string, Situation][])("reach %s", async (_, situation) => {
      const { data } = runLoad({ ...situation, regionEnergyUnits: servedRegionEnergyUnits });

      await expect(data).resolves.toMatchObject({ regionEnergyUnits: servedRegionEnergyUnits });
    });

    it.each([
      ["a visitor with no session who is not on a share", { host: TENANT_HOST }],
      ["a member on a host with no tenant", { host: "nocturne.run", memberPreferences: {} }],
    ] as [string, Situation][])("are not asked for on behalf of %s", async (_, situation) => {
      const { data, getDisplayPreferenceOptions } = runLoad(situation);

      await expect(data).resolves.toMatchObject({ regionEnergyUnits: null });
      expect(getDisplayPreferenceOptions).not.toHaveBeenCalled();
    });

    it("leave the page standing when the call is refused", async () => {
      const { data } = runLoad({
        host: TENANT_HOST,
        memberPreferences: {},
        regionEnergyUnits: new Error("500"),
      });

      await expect(data).resolves.toMatchObject({ regionEnergyUnits: null });
    });
  });

  it.each([
    [
      "a signed-in member",
      { host: TENANT_HOST, memberPreferences: { glucoseUnits: "mg/dl" } },
      true,
    ],
    ["a guest", { host: TENANT_HOST, isGuestSession: true }, false],
    ["an anonymous visitor", { host: TENANT_HOST }, false],
    ["a share viewer", { host: SHARE_HOST, isShareHost: true }, false],
  ] as [string, Situation, boolean][])(
    "reports %s as having an account: %s",
    async (_, situation, hasAccount) => {
      await expect(runLoad(situation).data).resolves.toMatchObject({ hasAccount });
    }
  );
});
