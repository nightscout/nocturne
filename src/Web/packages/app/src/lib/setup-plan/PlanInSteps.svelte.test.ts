import { render } from "vitest-browser-svelte";
import { describe, expect, it } from "vitest";
import type { PlanProductId } from "#lib/constants/setup-plan.js";
import { collapsed } from "#lib/test-utils/words.js";
import { planParts } from "./plan-marks.js";
import PlanInSteps from "./PlanInSteps.svelte";

describe("PlanInSteps", () => {
  it.each<[PlanProductId[], number, string]>([
    [["dexcom", "glooko"], 0, "From your plan Dexcom and Glooko, in step 4."],
    [["dexcom"], 3, "From your plan Dexcom, in this step."],
    [
      ["dexcom", "guest-link", "email"],
      5,
      "From your plan Dexcom, Sharing, and Alerts, in the setup list after these steps.",
    ],
    [["dexcom", "loop"], 0, "From your plan Loop, in step 4."],
    [["nightscout", "loop"], 0, "From your plan Nightscout, in step 2."],
    [["clock"], 0, "Do these from the guide: A clock."],
    [[], 0, "This setup has nothing more to do from your plan."],
  ])("says for %j on step index %i where the next mark is", async (ids, current, line) => {
    const { container } = await render(PlanInSteps, {
      parts: planParts(ids, { stage: "core", connected: new Set() }),
      steps: { current, path: 1, connect: null, source: 3, configuring: null },
    });

    expect(collapsed(container.textContent)).toBe(line);
  });

  it("sends an app to the guide once Nightscout is connected", async () => {
    const { container } = await render(PlanInSteps, {
      parts: planParts(["nightscout", "loop"], {
        stage: "core",
        connected: new Set(["nightscout"]),
      }),
      steps: { current: 3, path: 1, connect: 2, source: null, configuring: null },
    });

    expect(collapsed(container.textContent)).toBe(
      "Move Loop with the guide. The people who look at Nightscout move first."
    );
  });

  it("says it with the rest of the guide, and never that nothing is left", async () => {
    const { container } = await render(PlanInSteps, {
      parts: planParts(["loop", "clock"], { stage: "core", connected: new Set(["nightscout"]) }),
      steps: { current: 3, path: 1, connect: 2, source: null, configuring: null },
    });

    expect(collapsed(container.textContent)).toBe(
      "Move Loop with the guide. The people who look at Nightscout move first. Do these from the guide: A clock."
    );
  });

  it("says it beside a mark in the setup list too", async () => {
    const { container } = await render(PlanInSteps, {
      parts: planParts(["loop", "guest-link"], {
        stage: "core",
        connected: new Set(["nightscout"]),
      }),
      steps: { current: 3, path: 1, connect: 2, source: null, configuring: null },
    });

    expect(collapsed(container.textContent)).toMatch(/^From your plan Sharing, .* Move Loop with/);
  });
});
