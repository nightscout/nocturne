import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { page as pageState } from "$app/state";
import { AdjustmentKind, type ExerciseAdjustmentList } from "#lib/api/index.js";

const remote = vi.hoisted(() => ({
  list: undefined as ExerciseAdjustmentList | undefined,
  reads: 0,
  saved: [] as unknown[],
}));

vi.mock("#lib/api/generated/exerciseAdjustments.generated.remote.js", () => ({
  getExerciseAdjustments: () => {
    remote.reads++;
    return { current: remote.list, error: undefined, loading: false };
  },
  saveExerciseAdjustments: async (body: unknown) => {
    remote.saved.push(body);
    return remote.list;
  },
}));

vi.mock("$app/navigation", () => ({ goto: vi.fn(async () => {}) }));

import ExerciseAdjustmentPicker from "./ExerciseAdjustmentPicker.svelte";

const activity = { kind: AdjustmentKind.TemporaryTarget, name: "Activity", key: "TemporaryTarget:name:activity" };
const hypo = { kind: AdjustmentKind.TemporaryTarget, name: "Hypo", key: "TemporaryTarget:name:hypo" };

const unsaved: ExerciseAdjustmentList = {
  saved: false,
  raisedTargetMgdl: 110,
  markedTemporaryTargets: 0,
  markedOverrides: 0,
  adjustments: [
    { identity: activity, uses: 3, durationMs: 3 * 3_600_000, targetLowMgdl: 140, targetHighMgdl: 140, suggested: true, marked: false },
    { identity: hypo, uses: 2, durationMs: 3_600_000, targetLowMgdl: 160, targetHighMgdl: 160, suggested: false, marked: false },
  ],
};

async function open() {
  render(ExerciseAdjustmentPicker);
  await page.getByRole("button", { name: "Select what counts as exercise" }).click();
}

describe("ExerciseAdjustmentPicker", () => {
  beforeEach(() => {
    remote.list = unsaved;
    remote.reads = 0;
    remote.saved = [];
    pageState.data = { effectivePermissions: ["tenant.settings"] };
  });

  it("reads the list only when it opens", async () => {
    render(ExerciseAdjustmentPicker);
    expect(remote.reads).toBe(0);

    await page.getByRole("button", { name: "Select what counts as exercise" }).click();

    await expect.element(page.getByText("Activity")).toBeVisible();
    expect(remote.reads).toBeGreaterThan(0);
  });

  it("starts from the suggested rows, and saves the ones ticked", async () => {
    await open();

    await expect.element(page.getByRole("checkbox", { name: "Activity" })).toBeChecked();
    await expect.element(page.getByRole("checkbox", { name: "Hypo" })).not.toBeChecked();

    await page.getByRole("button", { name: "Save" }).click();

    await expect.poll(() => remote.saved).toEqual([{ marked: [activity] }]);
  });

  it("shows a viewer who cannot manage the settings the list read-only, with the reason first", async () => {
    pageState.data = { effectivePermissions: ["reports.read", "treatments.read"] };

    await open();

    await expect
      .element(page.getByTestId("exercise-adjustment-read-only"))
      .toHaveTextContent("Only members who can manage this site's settings can change this.");
    await expect.element(page.getByRole("checkbox", { name: "Activity" })).toBeDisabled();
    await expect.element(page.getByRole("checkbox", { name: "Activity" })).not.toBeChecked();
    expect(page.getByRole("button", { name: "Save" }).elements()).toHaveLength(0);
  });

  it("tells a member limited to the most recent history, before Save, that it cannot change the choice", async () => {
    pageState.data = { effectivePermissions: ["tenant.settings"], limitTo24Hours: true };

    await open();

    await expect
      .element(page.getByTestId("exercise-adjustment-read-only"))
      .toHaveTextContent("You cannot change this, because you can see only the most recent history.");
    await expect.element(page.getByRole("checkbox", { name: "Activity" })).toBeDisabled();
    expect(page.getByRole("button", { name: "Save" }).elements()).toHaveLength(0);
  });

  it("tells the demo visitor it cannot change the choice", async () => {
    pageState.data = { effectivePermissions: ["tenant.settings"], refusedAsDemoSubject: true };

    await open();

    await expect.element(page.getByTestId("exercise-adjustment-read-only")).toHaveTextContent("You cannot change this in the demo.");
    expect(page.getByRole("button", { name: "Save" }).elements()).toHaveLength(0);
  });

  it("is not offered on a share", () => {
    pageState.data = { isShareHost: true };

    render(ExerciseAdjustmentPicker);

    expect(page.getByRole("button", { name: "Select what counts as exercise" }).elements()).toHaveLength(0);
  });
});
