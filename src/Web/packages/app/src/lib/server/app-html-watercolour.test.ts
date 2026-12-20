import { readFileSync } from "node:fs";
import { runInNewContext } from "node:vm";
import { describe, expect, it } from "vitest";

const appHtml = readFileSync(new URL("../../app.html", import.meta.url), "utf8");
const inline = appHtml.match(/<script nonce="%sveltekit\.nonce%">([\s\S]*?)<\/script>/)?.[1] ?? "";

interface Device {
  dark?: boolean;
  surface?: string;
  stored?: string | null;
  storageBlocked?: boolean;
  saveData?: boolean;
}

/** Runs app.html's inline script as a browser with this device's settings would. */
function run(device: Device = {}): Record<string, string> {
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
  runInNewContext(inline, { document: { documentElement: root }, localStorage, navigator });
  return root.dataset;
}

describe("app.html's watercolour script", () => {
  it("runs after the head SvelteKit renders, which holds mode-watcher's script", () => {
    expect(inline).not.toBe("");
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
});
