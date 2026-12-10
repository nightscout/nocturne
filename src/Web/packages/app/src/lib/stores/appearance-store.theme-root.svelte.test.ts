import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

vi.mock("mode-watcher", () => ({
  setMode: vi.fn(),
  mode: { current: "light" },
  userPrefersMode: { current: "system" },
}));

type Store = typeof import("./appearance-store.svelte");

let loads = 0;

async function loadStore(): Promise<Store> {
  loads += 1;
  return import(/* @vite-ignore */ `./appearance-store.svelte.ts?load=${loads}`);
}

const root = document.documentElement;
const themeClasses = () => [...root.classList].filter((name) => name.endsWith("-theme"));

describe("colour theme on the document root", () => {
  beforeEach(() => {
    localStorage.clear();
    document.cookie = "nocturne-prefs=;path=/;max-age=0";
  });

  afterEach(() => {
    root.classList.remove("trio-theme", "aaps-theme", "classic-theme", "nightscout-theme");
  });

  it("leaves the class the server rendered untouched when hydration applies the same theme", async () => {
    const store = await loadStore();
    store.colorTheme.current = "trio";
    root.classList.add("trio-theme");
    const observer = new MutationObserver(() => {});
    observer.observe(root, { attributes: true, attributeFilter: ["class"] });

    store.applyTenantPresentation(null);

    expect(observer.takeRecords()).toEqual([]);
    expect(themeClasses()).toEqual(["trio-theme"]);
    observer.disconnect();
  });

  it("leaves the root to the server's markup when the module loads", async () => {
    document.cookie = `nocturne-prefs=${encodeURIComponent(JSON.stringify({ colorTheme: "trio" }))};path=/`;

    const store = await loadStore();
    await new Promise((resolve) => setTimeout(resolve));

    expect(store.colorTheme.current).toBe("trio");
    expect(themeClasses()).toEqual([]);
  });

  it("swaps the class when the theme changes", async () => {
    const store = await loadStore();

    store.setColorTheme("classic");
    expect(themeClasses()).toEqual(["classic-theme"]);

    store.setColorTheme("aaps");
    expect(themeClasses()).toEqual(["aaps-theme"]);

    store.setColorTheme("nocturne");
    expect(themeClasses()).toEqual([]);
  });

  it("agrees with the server's table for every theme", async () => {
    const store = await loadStore();
    store.setColorTheme("classic");

    for (const [theme, className] of Object.entries(store.THEME_ROOT_CLASS)) {
      store.setColorTheme(theme as keyof typeof store.THEME_ROOT_CLASS);
      expect(themeClasses(), theme).toEqual(className ? [className] : []);
    }
  });
});
