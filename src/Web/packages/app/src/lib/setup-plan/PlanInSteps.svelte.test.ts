import { render } from "vitest-browser-svelte";
import { afterEach, describe, expect, it } from "vitest";
import type { PlanProductId } from "#lib/constants/setup-plan.js";
import { collapsed } from "#lib/test-utils/words.js";
import { guidePlan } from "./guide-plan.svelte.js";
import { writePlan } from "./plan-storage.js";
import PlanInSteps from "./PlanInSteps.svelte";

afterEach(() => {
  writePlan(null);
  guidePlan.restore();
});

describe("PlanInSteps", () => {
  it.each<[PlanProductId[], number, string]>([
    [["dexcom", "glooko"], 0, "In your plan: Dexcom and Glooko, in step 4."],
    [["dexcom"], 3, "In your plan: Dexcom, in this step."],
    [
      ["dexcom", "guest-link", "email"],
      5,
      "In your plan: Dexcom, Sharing, and Alerts, in the setup list after these steps.",
    ],
    [["clock"], 0, "This setup has nothing more to do from your plan."],
  ])("says for %j on step index %i where the next mark is", async (ids, current, line) => {
    writePlan({ ids });
    guidePlan.restore();
    guidePlan.accept();
    const { container } = await render(PlanInSteps, {
      connected: new Set<string>(),
      steps: { current, path: 1, connect: null, source: 3, configuring: null },
    });

    expect(collapsed(container.textContent)).toBe(line);
  });
});
