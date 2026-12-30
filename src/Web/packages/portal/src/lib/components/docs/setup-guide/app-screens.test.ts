import { readdirSync } from "node:fs";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";
import { APP_SCREENS, missingScreens, screenAt, tokenPath } from "./app-screens.js";

const here = dirname(fileURLToPath(import.meta.url));
const routes = resolve(here, "../../../../../../app/src/routes");
const pages = readdirSync(routes, { recursive: true, encoding: "utf8" }).filter((name) =>
  /\+page(?:@[^/\\]*)?\.svelte$/.test(name)
);

describe("the screens of Nocturne that the guide opens", () => {
  it("are all in the app", () => {
    expect(pages.length).toBeGreaterThan(100);
    expect(missingScreens(pages), "a step links a screen that the app does not have now").toEqual(
      []
    );
  });

  it.each(APP_SCREENS)("are found missing when the app removes %s", (screen) => {
    const rest = pages.filter((page) => missingScreens([page], [screen]).length > 0);
    expect(rest.length).toBeLessThan(pages.length);
    expect(missingScreens(rest)).toEqual([screen]);
  });

  it("are the screens of an address with a connector or an app in it", () => {
    expect(screenAt("/settings/connectors/dexcom")).toBe("/settings/connectors/[connector]");
    expect(screenAt("/settings/connectors/google-health")).toBe(
      "/settings/connectors/google-health"
    );
    expect(screenAt("/settings/connectors?connect=loop")).toBe("/settings/connectors");
    expect(screenAt(tokenPath("sugarmate"))).toBe("/settings/connectors");
    expect(screenAt("/settings/connectors/dexcom/more")).toBeUndefined();
    expect(screenAt("/setupXalerts")).toBeUndefined();
  });
});
