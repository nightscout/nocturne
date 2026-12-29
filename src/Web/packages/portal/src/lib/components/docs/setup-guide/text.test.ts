import { describe, expect, it } from "vitest";
import { product } from "./products.js";
import { stepText } from "./text.svelte.js";

describe("stepText", () => {
  it("names the product of the step", () => {
    expect(stepText("add-connector", product("dexcom").name)).toContain("add Dexcom");
    expect(stepText("create-app-token", product("loop").name)).toContain("API token for Loop");
  });

  it("keeps the alarms of the devices on", () => {
    expect(stepText("keep-device-alarms")).toBe(
      "Keep the alarms of your CGM app, pump and loop app on. Nocturne does not replace them."
    );
  });

  it("turns write-back on, so that Nightscout still shows the data of an app that moved", () => {
    expect(stepText("turn-on-write-back")).toContain("turn on Enable write-back");
  });

  it("checks the apps, the followers and the alerts before Nightscout stops", () => {
    expect(stepText("check-every-app")).toMatch(/shows Active.*who follows you can open Nocturne/);
    expect(stepText("check-alerts")).toContain("alert rules in Nocturne reach you");
  });
});
