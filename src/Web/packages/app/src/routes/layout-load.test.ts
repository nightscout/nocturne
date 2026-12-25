import { beforeEach, describe, expect, it, vi } from "vitest";
import { servedRegionEnergyUnits } from "#lib/test-fixtures/served-region-energy-units.js";

vi.mock("$app/env", () => ({ browser: true, building: false, dev: false }));

const registerPreferenceCookieDomain = vi.fn();
const registerPreferencesWriteThrough = vi.fn();
const registerRegionEnergyUnits = vi.fn();
const reconcilePreferences = vi.fn();
const showTenantDefaultUnits = vi.fn();
const applyTenantPresentation = vi.fn();
const presentOwnerPreferences = vi.fn();

vi.mock("#lib/stores/appearance-store.svelte.js", () => ({
  registerPreferenceCookieDomain: (...args: unknown[]) => registerPreferenceCookieDomain(...args),
  registerPreferencesWriteThrough: (...args: unknown[]) => registerPreferencesWriteThrough(...args),
  registerRegionEnergyUnits: (...args: unknown[]) => registerRegionEnergyUnits(...args),
  reconcilePreferences: (...args: unknown[]) => reconcilePreferences(...args),
  showTenantDefaultUnits: (...args: unknown[]) => showTenantDefaultUnits(...args),
  applyTenantPresentation: (...args: unknown[]) => applyTenantPresentation(...args),
  presentOwnerPreferences: (...args: unknown[]) => presentOwnerPreferences(...args),
  preferredLanguage: { current: "en" },
  isSupportedLocale: (locale: string) => locale === "en",
  setLanguage: vi.fn(),
}));

const updateDisplayPreferences = vi.fn();
const getChartOptions = vi.fn();

vi.mock("#lib/api/user-preferences.remote.js", () => ({
  updateDisplayPreferences: (...args: unknown[]) => updateDisplayPreferences(...args),
}));
vi.mock("#lib/api/generated/metadatas.generated.remote.js", () => ({
  getChartOptions: () => getChartOptions(),
}));

// The real loaders read catalogs that only a wuchale build compiles.
vi.mock("wuchale/load-utils", () => ({ loadLocale: vi.fn() }));
vi.mock("@nocturne/translations/main.loader.svelte.js", () => ({}));
vi.mock("@nocturne/translations/js.loader.js", () => ({}));

const { load } = await import("./+layout");

type LoadEvent = Parameters<typeof load>[0];

function runLoad(data: Record<string, unknown>) {
  return load({
    url: new URL("https://example.test/"),
    data,
  } as unknown as LoadEvent);
}

/**
 * The universal layout load's wiring of the preference store. A share host is a sibling of every
 * tenant host under one base domain, so what it is allowed to persist is the whole question.
 */
describe("root layout universal load", () => {
  beforeEach(() => {
    registerPreferenceCookieDomain.mockClear();
    registerPreferencesWriteThrough.mockClear();
    reconcilePreferences.mockClear();
    showTenantDefaultUnits.mockClear();
    applyTenantPresentation.mockClear();
    presentOwnerPreferences.mockClear();
    updateDisplayPreferences.mockClear();
    getChartOptions.mockReset();
  });

  it("draws a share viewer with the link owner's preferences, not reconciling them as the viewer's", async () => {
    await runLoad({
      isShareHost: true,
      isAuthenticated: false,
      baseDomain: "nocturne.run",
      serverPreferences: { glucoseUnits: "mmol" },
    });

    expect(presentOwnerPreferences).toHaveBeenCalledWith({ glucoseUnits: "mmol" });
    expect(reconcilePreferences).not.toHaveBeenCalled();
  });

  it("never widens the preference cookie or writes back from a share host", async () => {
    await runLoad({
      isShareHost: true,
      isAuthenticated: false,
      baseDomain: "nocturne.run",
      serverPreferences: { glucoseUnits: "mmol" },
    });

    expect(registerPreferenceCookieDomain).not.toHaveBeenCalled();
    expect(registerPreferencesWriteThrough).not.toHaveBeenCalledWith(expect.any(Function));
  });

  it("saves a signed-in member's preferences without a prediction horizon the API does not offer", async () => {
    getChartOptions.mockResolvedValue({ predictionMinutes: [15, 30, 60] });
    await runLoad({ isShareHost: false, hasAccount: true, baseDomain: "nocturne.run" });
    const write = registerPreferencesWriteThrough.mock.calls.at(-1)?.[0];

    await write({ glucoseUnits: "mmol", prediction: { enabled: true, minutes: 45 } });
    await write({ glucoseUnits: "mmol", prediction: { enabled: true, minutes: 60 } });

    expect(updateDisplayPreferences.mock.calls).toEqual([
      [{ glucoseUnits: "mmol", prediction: { enabled: true, minutes: undefined } }],
      [{ glucoseUnits: "mmol", prediction: { enabled: true, minutes: 60 } }],
    ]);
  });

  it("keeps both registered for a signed-in member", async () => {
    await runLoad({
      isShareHost: false,
      isAuthenticated: true,
      hasAccount: true,
      baseDomain: "nocturne.run",
      user: { preferences: { glucoseUnits: "mg/dl" } },
      serverPreferences: { glucoseUnits: "mg/dl" },
    });

    expect(registerPreferenceCookieDomain).toHaveBeenCalledWith("nocturne.run");
    expect(registerPreferencesWriteThrough).toHaveBeenCalledWith(expect.any(Function));
    expect(reconcilePreferences).toHaveBeenCalledWith({ glucoseUnits: "mg/dl" });
  });

  it("offers a signed-in member the tenant default units after their own", async () => {
    await runLoad({
      isShareHost: false,
      isAuthenticated: true,
      hasAccount: true,
      baseDomain: "nocturne.run",
      user: { preferences: {}, defaultGlucoseUnits: "mmol" },
      serverPreferences: {},
    });

    expect(showTenantDefaultUnits).toHaveBeenCalledWith("mmol");
    expect(reconcilePreferences.mock.invocationCallOrder[0]).toBeLessThan(
      showTenantDefaultUnits.mock.invocationCallOrder[0]
    );
  });

  it.each([
    ["a guest", { isAuthenticated: true, hasAccount: false }],
    ["an anonymous visitor", { isAuthenticated: false, hasAccount: false }],
  ])(
    "withdraws the write-through and never reconciles for %s, but still sets the cookie domain",
    async (_, viewer) => {
      await runLoad({
        isShareHost: false,
        baseDomain: "nocturne.run",
        serverPreferences: null,
        ...viewer,
      });

      expect(registerPreferenceCookieDomain).toHaveBeenCalledWith("nocturne.run");
      expect(registerPreferencesWriteThrough).toHaveBeenCalledTimes(1);
      expect(registerPreferencesWriteThrough).toHaveBeenCalledWith(null);
      expect(reconcilePreferences).not.toHaveBeenCalled();
    }
  );

  it("leaves nothing registered when a member's layout reloads as a guest", async () => {
    const base = { isShareHost: false, baseDomain: "nocturne.run", serverPreferences: null };
    await runLoad({ ...base, isAuthenticated: true, hasAccount: true });
    await runLoad({ ...base, isAuthenticated: true, hasAccount: false });

    expect(registerPreferencesWriteThrough.mock.calls.map(([fn]) => typeof fn)).toEqual([
      "function",
      "object",
    ]);
    expect(registerPreferencesWriteThrough.mock.lastCall?.[0]).toBeNull();
  });

  it("falls a guest back to the tenant's presentation", async () => {
    await runLoad({
      isShareHost: false,
      isAuthenticated: true,
      hasAccount: false,
      baseDomain: "nocturne.run",
      serverPreferences: null,
      tenantPreferences: { glucoseUnits: "mmol" },
    });

    expect(applyTenantPresentation).toHaveBeenCalledWith({ glucoseUnits: "mmol" });
  });

  it("hands the store the energy units served for the regions", async () => {
    await runLoad({ hasAccount: false, regionEnergyUnits: servedRegionEnergyUnits });

    expect(registerRegionEnergyUnits).toHaveBeenCalledWith(servedRegionEnergyUnits);
  });
});
