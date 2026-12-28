import { beforeEach, describe, expect, it, vi } from "vitest";
import { servedRegionEnergyUnits } from "#lib/test-fixtures/served-region-energy-units.js";

vi.mock("mode-watcher", () => ({
  setMode: vi.fn(),
  mode: { current: "light" },
  userPrefersMode: { current: "system" },
}));

type Store = typeof import("./appearance-store.svelte");

let loads = 0;

/** A fresh store that has read the served units, as a new document load would build it. */
async function loadStore(): Promise<Store> {
  loads += 1;
  const store: Store = await import(
    /* @vite-ignore */ `./appearance-store.svelte.ts?energy=${loads}`
  );
  store.registerRegionEnergyUnits(servedRegionEnergyUnits);
  return store;
}

/** What this tab hears when another tab of the site stores a value. */
function storedInAnotherTab(key: string, value: string): void {
  window.dispatchEvent(new StorageEvent("storage", { key, newValue: JSON.stringify(value) }));
}

describe("the food energy unit of a person who follows their region", () => {
  beforeEach(() => {
    localStorage.clear();
    document.cookie = "nocturne-prefs=;path=/;max-age=0";
    document.cookie = "nocturne-glucose-units=;path=/;max-age=0";
  });

  it("changes with a region format picked in another tab", async () => {
    const store = await loadStore();
    store.reconcilePreferences({ regionFormat: "en-GB" });
    expect(store.getEnergyUnit()).toBe("kcal");

    storedInAnotherTab("nocturne-region-format", "en-AU");

    expect(store.getEnergyUnit()).toBe("kJ");
  });

  it("changes when another tab goes back to following the region", async () => {
    const store = await loadStore();
    store.reconcilePreferences({ regionFormat: "en-AU", energyUnit: "kcal" });
    expect(store.getEnergyUnit()).toBe("kcal");

    storedInAnotherTab("nocturne-energy-unit", "");

    expect(store.getEnergyUnit()).toBe("kJ");
  });

  it("is the guest's own region's, not the owner's", async () => {
    localStorage.setItem("nocturne-region-format", JSON.stringify("en-GB"));
    const store = await loadStore();

    store.applyTenantPresentation({ regionFormat: "en-AU", energyUnit: "" });
    expect(store.getEnergyUnit()).toBe("kcal");

    store.regionFormat.current = "en-AU";
    expect(store.getEnergyUnit()).toBe("kJ");
  });

  it("is the owner's for a guest who picked no region, and the default once the guest is gone", async () => {
    const store = await loadStore();

    store.applyTenantPresentation({ regionFormat: "en-AU" });
    expect(store.getEnergyUnit()).toBe("kJ");

    store.applyTenantPresentation(null);
    expect(store.getEnergyUnit()).toBe("kcal");
  });

  it("is a unit the owner chose, for a guest who picked only a region", async () => {
    localStorage.setItem("nocturne-region-format", JSON.stringify("en-GB"));
    const store = await loadStore();

    store.applyTenantPresentation({ regionFormat: "en-AU", energyUnit: "kJ" });

    expect(store.getEnergyUnit()).toBe("kJ");
  });

  it("outlives a layout load that could not read the served units", async () => {
    const store = await loadStore();
    store.reconcilePreferences({ regionFormat: "en-AU" });

    store.registerRegionEnergyUnits(null);

    expect(store.getEnergyUnit()).toBe("kJ");
  });
});
