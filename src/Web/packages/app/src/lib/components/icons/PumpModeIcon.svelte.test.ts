import { render } from "vitest-browser-svelte";
import { describe, it, expect } from "vitest";
import { PumpModeState } from "#lib/api/index.js";
import { PumpModeIcon } from "@nocturne/charts/icons";

async function iconClass(state: string): Promise<string> {
  const { container } = await render(PumpModeIcon, { state });
  return container.querySelector("svg")?.getAttribute("class") ?? "";
}

describe("PumpModeIcon", () => {
  it("draws the ease off icon for PumpModeState.EaseOff", async () => {
    expect(await iconClass(PumpModeState.EaseOff)).toContain("trending-down");
  });

  it("draws a different icon for each of two other modes", async () => {
    const boost = await iconClass(PumpModeState.Boost);
    const sleep = await iconClass(PumpModeState.Sleep);
    expect(boost).not.toContain("trending-down");
    expect(sleep).not.toContain("trending-down");
    expect(boost).not.toBe(sleep);
  });
});
