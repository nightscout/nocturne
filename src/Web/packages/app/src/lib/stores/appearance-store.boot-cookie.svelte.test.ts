import { beforeEach, describe, expect, it, vi } from "vitest";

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

async function bootCookie() {
  const { PREFS_COOKIE_NAME, UNITS_COOKIE_NAME, parsePrefsCookie, readCookieFrom } = await loadStore();
  return {
    prefs: parsePrefsCookie(readCookieFrom(document.cookie, PREFS_COOKIE_NAME)),
    units: readCookieFrom(document.cookie, UNITS_COOKIE_NAME) || null,
  };
}

const setPrefsCookie = (prefs: object) => {
  document.cookie = `nocturne-prefs=${encodeURIComponent(JSON.stringify(prefs))};path=/`;
};

describe("the cookie at boot", () => {
  beforeEach(() => {
    localStorage.clear();
    document.cookie = "nocturne-prefs=;path=/;max-age=0";
    document.cookie = "nocturne-glucose-units=;path=/;max-age=0";
  });

  it("gains a theme that only localStorage holds", async () => {
    localStorage.setItem("nocturne-color-theme", JSON.stringify("trio"));
    setPrefsCookie({ timeFormat: "24" });

    const { prefs } = await bootCookie();

    expect(prefs).toMatchObject({ colorTheme: "trio", timeFormat: "24" });
  });

  it("keeps a field the cookie holds over the one in localStorage", async () => {
    localStorage.setItem("nocturne-color-theme", JSON.stringify("trio"));
    setPrefsCookie({ colorTheme: "classic" });

    const { prefs } = await bootCookie();

    expect(prefs).toMatchObject({ colorTheme: "classic" });
  });

  it("does not take glucose units from localStorage", async () => {
    localStorage.setItem("nocturne-glucose-units", JSON.stringify("mmol"));
    localStorage.setItem("nocturne-color-theme", JSON.stringify("trio"));

    const { prefs, units } = await bootCookie();

    expect(prefs).toMatchObject({ colorTheme: "trio" });
    expect(prefs).not.toHaveProperty("glucoseUnits");
    expect(units).toBeNull();
    expect(localStorage.getItem("nocturne-glucose-units")).toBeNull();
  });

  it("writes nothing the device holds only as a default", async () => {
    setPrefsCookie({ timeFormat: "24" });

    const { prefs } = await bootCookie();

    expect(prefs).toMatchObject({ timeFormat: "24" });
    expect(prefs).not.toHaveProperty("colorTheme");
    expect(prefs).not.toHaveProperty("glucoseRangePalette");
  });
});
