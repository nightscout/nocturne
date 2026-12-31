import { readFileSync } from "node:fs";
import { runInNewContext } from "node:vm";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { PLAN_KEY } from "#lib/setup-plan/plan-storage.js";

const appHtml = readFileSync(new URL("../../app.html", import.meta.url), "utf8");
const scripts = [...appHtml.matchAll(/<script nonce="%sveltekit\.nonce%">([\s\S]*?)<\/script>/g)];
const inline = scripts.map(([, source]) => source!).find((s) => s.includes("nwcSurface")) ?? "";

interface Device {
  dark?: boolean;
  surface?: string;
  stored?: string | null;
  storageBlocked?: boolean;
  saveData?: boolean;
  lowScreen?: boolean;
  /** How long ago the server rendered the reading in the page; no reading when absent. */
  readingAgeMs?: number;
  /** What the tab holds of a setup guide plan, and the fragment of the address. */
  plan?: string;
  hash?: string;
}

/** Calls the page's listeners for an event, as the browser does. */
type Fire = (event: "visibilitychange" | "pageshow") => void;

/** Runs app.html's inline script as a browser with this device's settings would. */
function run(device: Device = {}): Record<string, string> {
  return open(device).dataset;
}

function open(device: Device): { dataset: Record<string, string>; fire: Fire } {
  const root = {
    dataset: (device.surface ? { nwcSurface: device.surface } : {}) as Record<string, string>,
    classList: { contains: (name: string) => name === "dark" && device.dark === true },
  };
  const localStorage = {
    getItem: () => {
      if (device.storageBlocked) throw new Error("blocked");
      return device.stored ?? null;
    },
  };
  const navigator = {
    connection: device.saveData === undefined ? undefined : { saveData: device.saveData },
  };
  const querySelector = (selector: string) =>
    selector === 'meta[name="served-at"]' && device.readingAgeMs !== undefined
      ? { content: String(Date.now() - device.readingAgeMs) }
      : null;
  const listeners = new Map<string, () => void>();
  const addEventListener = (event: string, listener: () => void) => listeners.set(event, listener);
  const matchMedia = (query: string) => ({
    matches: query === "(max-height: 479.98px)" && device.lowScreen === true,
  });
  runInNewContext(inline, {
    matchMedia,
    document: { documentElement: root, querySelector, addEventListener },
    addEventListener,
    setInterval,
    clearInterval,
    Date,
    localStorage,
    sessionStorage: {
      getItem: (key: string) => (key === PLAN_KEY ? (device.plan ?? null) : null),
    },
    location: { hash: device.hash ?? "" },
    navigator,
  });
  return { dataset: root.dataset, fire: (event) => listeners.get(event)?.() };
}

describe("app.html's script", () => {
  it("runs after the theme script and after the head SvelteKit renders", () => {
    expect(inline).not.toBe("");
    expect(appHtml.indexOf("%nocturne.theme%")).toBeGreaterThan(-1);
    expect(appHtml.indexOf("%nocturne.theme%")).toBeLessThan(appHtml.indexOf(inline));
    expect(appHtml.indexOf("%sveltekit.head%")).toBeGreaterThan(-1);
    expect(appHtml.indexOf("%sveltekit.head%")).toBeLessThan(appHtml.indexOf(inline));
  });

  it("reads the key the illustrations store writes", () => {
    const store = readFileSync(
      new URL("../stores/illustrations.svelte.ts", import.meta.url),
      "utf8"
    );
    const key = store.match(/const STORAGE_KEY = "([^"]+)"/)?.[1];

    expect(key).toBeTruthy();
    expect(inline).toContain(`localStorage.getItem("${key}")`);
  });

  it("names the surface the page's theme class gives", () => {
    expect(run({ dark: true }).nwcSurface).toBe("dark");
    expect(run({ dark: false }).nwcSurface).toBe("light");
  });

  it("keeps the dark surface the server named for a theme that is dark by itself", () => {
    expect(run({ dark: false, surface: "dark" }).nwcSurface).toBe("dark");
  });

  it("replaces the light surface the server named where the page turned out dark", () => {
    expect(run({ dark: true, surface: "light" }).nwcSurface).toBe("dark");
  });

  it.each(["still", "off"])("writes the stored %s presentation", (stored) => {
    expect(run({ stored }).nwcPresentation).toBe(stored);
  });

  it.each([
    ["nothing stored", {}],
    ["a stored animated", { stored: "animated" }],
    ["an unknown stored value", { stored: "sparkly" }],
    ["blocked storage", { storageBlocked: true }],
  ])("writes no presentation for %s", (_, device) => {
    const dataset = run({ dark: true, ...device });

    expect(dataset.nwcPresentation).toBeUndefined();
    expect(dataset.nwcSurface).toBe("dark");
  });

  it("marks a browser saving data, and no other", () => {
    expect(run({ saveData: true }).saveData).toBe("");
    expect(run({ saveData: false }).saveData).toBeUndefined();
    expect(run().saveData).toBeUndefined();
  });

  it("marks a low screen, and no other", () => {
    expect(run({ lowScreen: true }).lowScreen).toBe("");
    expect(run().lowScreen).toBeUndefined();
  });

  it.each([
    ["just rendered", 1_000, undefined],
    ["two minutes old", 120_000, ""],
    ["two minutes ahead of this device's clock", -120_000, ""],
  ])("treats a document %s as its reading's age says", (_, readingAgeMs, marked) => {
    expect(run({ readingAgeMs }).oldDocument).toBe(marked);
  });

  it("marks no document that holds no reading", () => {
    expect(run().oldDocument).toBeUndefined();
  });

  describe("in a page that stays open", () => {
    beforeEach(() => vi.useFakeTimers());
    afterEach(() => vi.useRealTimers());

    it("marks one whose scripts never arrive once its reading is a minute old", () => {
      const { dataset } = open({ readingAgeMs: 10_000 });

      vi.advanceTimersByTime(50_000);
      expect(dataset.oldDocument).toBeUndefined();
      vi.advanceTimersByTime(5_000);
      expect(dataset.oldDocument).toBe("");
      expect(vi.getTimerCount()).toBe(0);
    });

    it("still marks one when the clock was set back while it waited", () => {
      const { dataset } = open({ readingAgeMs: 10_000 });
      vi.advanceTimersByTime(45_000);
      vi.setSystemTime(Date.now() - 2_000);

      vi.advanceTimersByTime(10_000);

      expect(dataset.oldDocument).toBe("");
    });

    it.each(["visibilitychange", "pageshow"] as const)(
      "marks one whose timer slept with the device on %s",
      (event) => {
        const { dataset, fire } = open({ readingAgeMs: 1_000 });
        vi.setSystemTime(Date.now() + 3_600_000);
        expect(dataset.oldDocument).toBeUndefined();

        fire(event);

        expect(dataset.oldDocument).toBe("");
      }
    );

    it("leaves a hydrated one alone", () => {
      const { dataset, fire } = open({ readingAgeMs: 1_000 });
      dataset.hydrated = "";

      vi.advanceTimersByTime(3_600_000);
      fire("visibilitychange");

      expect(dataset.oldDocument).toBeUndefined();
      expect(vi.getTimerCount()).toBe(0);
    });
  });
});

describe("a setup guide plan", () => {
  it.each([
    ["in the address", { hash: "#plan=dexcom" }],
    ["in the tab", { plan: '{"ids":["dexcom"]}' }],
  ])("keeps the setup page from showing first when it is %s", (_, device) => {
    expect(run(device).planHeld).toBe("");
  });

  it.each([
    ["no plan", {}],
    ["another fragment", { hash: "#plan" }],
  ])("holds nothing back with %s", (_, device) => {
    expect(run(device).planHeld).toBeUndefined();
  });
});

it("leaves the browser to keep the page off the notch of a phone", () => {
  expect(appHtml).toContain('<meta name="viewport"');
  expect(appHtml).not.toContain("viewport-fit");
});
