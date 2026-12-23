import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it } from "vitest";
import {
  TrackerCategory,
  type TrackerDefinitionDto,
  type TrackerInstanceDto,
} from "@nocturne/api-client";
import TrackerPillBar from "./TrackerPillBar.svelte";

const HOUR = 3600_000;
const now = Date.UTC(2026, 9, 25, 12, 0, 0);

const DEFINITION: TrackerDefinitionDto = {
  id: "def",
  name: "Infusion Site",
  category: TrackerCategory.Cannula,
  lifespanHours: 72,
};

const run = (shownFrom: number): TrackerInstanceDto => ({
  id: "run",
  definitionId: "def",
  definitionName: "Infusion Site",
  startedAt: new Date(now - 30 * HOUR).toISOString(),
  ageHours: 30,
  shownFrom: new Date(shownFrom).toISOString(),
});

const pill = () => page.getByRole("button", { name: /Infusion Site/ });

describe("TrackerPillBar", () => {
  it("shows a pill when the clock passes the time the server resolved", async () => {
    const instance = run(now + 2 * HOUR);
    const screen = await render(TrackerPillBar, {
      instances: [instance],
      definitions: [DEFINITION],
      now,
    });
    expect(pill().elements()).toHaveLength(0);

    await screen.rerender({
      instances: [instance],
      definitions: [DEFINITION],
      now: now + 2 * HOUR - 1,
    });
    expect(pill().elements()).toHaveLength(0);

    await screen.rerender({
      instances: [instance],
      definitions: [DEFINITION],
      now: now + 2 * HOUR,
    });
    await expect.element(pill()).toBeVisible();
  });

  it("never shows a pill for a tracker with no show time", async () => {
    const instance: TrackerInstanceDto = { ...run(now - HOUR), shownFrom: undefined };
    await render(TrackerPillBar, {
      instances: [instance],
      definitions: [DEFINITION],
      now: now + 100 * HOUR,
    });

    expect(pill().elements()).toHaveLength(0);
  });
});
