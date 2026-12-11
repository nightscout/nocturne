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

async function bootCookie() {
  const { PREFS_COOKIE_NAME, UNITS_COOKIE_NAME, parsePrefsCookie, readCookieFrom } =
    await loadStore();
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

  it("keeps a nested cookie key the store does not know, beside the fields the device adds", async () => {
    localStorage.setItem("nocturne-prediction-minutes", JSON.stringify(45));
    localStorage.setItem("nocturne-chart-show-points", JSON.stringify(false));
    setPrefsCookie({
      chart: { someFutureKey: "kept", areaMode: "gradient" },
      prediction: { futurePrediction: 7 },
    });

    const { prefs } = await bootCookie();

    expect(prefs?.chart).toMatchObject({
      someFutureKey: "kept",
      areaMode: "gradient",
      showPoints: false,
    });
    expect(prefs?.prediction).toMatchObject({ futurePrediction: 7, minutes: 45 });
  });

  it("repairs a field the cookie holds in a form the store cannot read", async () => {
    localStorage.setItem("nocturne-color-theme", JSON.stringify("trio"));
    setPrefsCookie({ colorTheme: 42 });

    const { prefs } = await bootCookie();

    expect(prefs).toMatchObject({ colorTheme: "trio" });
  });

  describe("on the wrapped host", () => {
    beforeEach(() => {
      document.cookie = "nocturne-language=;path=/;max-age=0";
      document.documentElement.setAttribute("data-wrapped-host", "");
    });
    afterEach(() => document.documentElement.removeAttribute("data-wrapped-host"));

    it("writes no cookie at boot, for a preference change or for the language", async () => {
      localStorage.setItem("nocturne-color-theme", JSON.stringify("trio"));
      const store = await loadStore();

      store.chartShowPoints.current = false;
      store.setColorScheme("light");
      vi.spyOn(console, "warn").mockImplementation(() => {});
      await store.setLanguage("fr").catch(() => {});

      for (const name of ["nocturne-prefs", "nocturne-glucose-units", "nocturne-language"]) {
        expect(document.cookie, name).not.toContain(`${name}=`);
      }
    });
  });

  describe("after boot", () => {
    const futureCookie = {
      colorTheme: "trio",
      chart: { someFutureKey: "kept", areaMode: "deviation" },
      someFutureField: 1,
    };

    async function bootedStore() {
      setPrefsCookie(futureCookie);
      const store = await loadStore();
      const cookie = () =>
        store.parsePrefsCookie(store.readCookieFrom(document.cookie, store.PREFS_COOKIE_NAME));
      return { store, cookie };
    }

    it("keeps unknown keys when the server's saved preferences are applied", async () => {
      const { store, cookie } = await bootedStore();

      store.reconcilePreferences({ timeFormat: "24", chart: { showPoints: false } });

      expect(cookie()).toMatchObject({
        timeFormat: "24",
        someFutureField: 1,
        chart: { someFutureKey: "kept", showPoints: false },
      });
    });

    it("keeps unknown keys when a preference changes", async () => {
      const { store, cookie } = await bootedStore();

      store.chartShowPoints.current = false;

      expect(cookie()).toMatchObject({
        someFutureField: 1,
        chart: { someFutureKey: "kept", showPoints: false, areaMode: "deviation" },
      });
    });

    it("leaves a field the device cleared out of the cookie", async () => {
      const { store, cookie } = await bootedStore();

      store.colorTheme.forget();
      store.chartAreaMode.forget();
      store.chartShowPoints.current = false;

      expect(cookie()).not.toHaveProperty("colorTheme");
      expect(cookie()?.chart).not.toHaveProperty("areaMode");
      expect(cookie()?.chart).toMatchObject({ someFutureKey: "kept", showPoints: false });
    });
  });
});
