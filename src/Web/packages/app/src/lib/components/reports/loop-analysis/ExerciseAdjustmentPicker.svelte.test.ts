import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, onTestFinished, vi } from "vitest";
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
    return remoteQuery(() => remote.list);
  },
  saveExerciseAdjustments: async (body: unknown) => {
    remote.saved.push(body);
    return remote.list;
  },
}));

const goto = vi.hoisted(() => vi.fn((_url: string, _options?: unknown) => Promise.resolve()));
vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<typeof import("$app/navigation")>()),
  goto,
}));

import ExerciseAdjustmentPicker from "./ExerciseAdjustmentPicker.svelte";

const activity = {
  kind: AdjustmentKind.TemporaryTarget,
  name: "Activity",
  key: "TemporaryTarget:name:activity",
};
const hypo = {
  kind: AdjustmentKind.TemporaryTarget,
  name: "Hypo",
  key: "TemporaryTarget:name:hypo",
};

const unsaved: ExerciseAdjustmentList = {
  saved: false,
  raisedTargetMgdl: 110,
  markedTemporaryTargets: 0,
  markedOverrides: 0,
  adjustments: [
    {
      identity: activity,
      uses: 3,
      durationMs: 3 * 3_600_000,
      targetLowMgdl: 140,
      targetHighMgdl: 140,
      suggested: true,
      marked: false,
    },
    {
      identity: hypo,
      uses: 2,
      durationMs: 3_600_000,
      targetLowMgdl: 160,
      targetHighMgdl: 160,
      suggested: false,
      marked: false,
    },
  ],
};

const running = {
  kind: AdjustmentKind.Override,
  name: "Running",
  key: "Override:name:running",
};
const gym = {
  kind: AdjustmentKind.Override,
  name: "Gym",
  key: "Override:name:gym",
};

const keywordList = (notExercise: boolean): ExerciseAdjustmentList => ({
  saved: true,
  raisedTargetMgdl: 110,
  markedTemporaryTargets: 1,
  markedOverrides: 0,
  adjustments: [
    {
      identity: activity,
      uses: 3,
      durationMs: 3 * 3_600_000,
      suggested: true,
      marked: true,
      countsAsExercise: true,
    },
    {
      identity: running,
      uses: 1,
      durationMs: 3_600_000,
      suggested: false,
      marked: false,
      namedLikeExercise: true,
      notExercise,
      countsAsExercise: !notExercise,
    },
    {
      identity: gym,
      uses: 0,
      suggested: false,
      marked: false,
      namedLikeExercise: true,
      notExercise: true,
      countsAsExercise: false,
    },
  ],
});

async function open() {
  await render(ExerciseAdjustmentPicker);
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
    await render(ExerciseAdjustmentPicker);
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

    await expect.poll(() => remote.saved).toEqual([{ marked: [activity], notExercise: [] }]);
  });

  it("loads the page again at the address that is shown", async () => {
    const before = pageState.url;
    pageState.url = new URL("http://localhost/reports/loop-analysis/loop-health?coach=tour");
    const url = new URL("http://localhost/reports/loop-analysis/loop-health?days=30");
    pageState.shallow = { params: null, route: null, url };
    onTestFinished(() => {
      pageState.url = before;
      pageState.shallow = null;
    });
    await open();
    await page.getByRole("button", { name: "Save" }).click();

    await expect.poll(() => goto.mock.lastCall?.[0]).toBe(url.href);
  });

  it("shows a viewer who cannot manage the settings the list read-only, with the reason first", async () => {
    pageState.data = {
      effectivePermissions: ["reports.read", "treatments.read"],
    };

    await open();

    await expect
      .element(page.getByTestId("exercise-adjustment-read-only"))
      .toMatchTextContent("Only members who can manage this site's settings can change this.");
    await expect.element(page.getByRole("checkbox", { name: "Activity" })).toBeDisabled();
    await expect.element(page.getByRole("checkbox", { name: "Activity" })).not.toBeChecked();
    expect(page.getByRole("button", { name: "Save" }).elements()).toHaveLength(0);
  });

  it("tells a member limited to the most recent history, before Save, that it cannot change the choice", async () => {
    pageState.data = {
      effectivePermissions: ["tenant.settings"],
      limitTo24Hours: true,
    };

    await open();

    await expect
      .element(page.getByTestId("exercise-adjustment-read-only"))
      .toMatchTextContent(
        "You cannot change this, because you can see only the most recent history."
      );
    await expect.element(page.getByRole("checkbox", { name: "Activity" })).toBeDisabled();
    expect(page.getByRole("button", { name: "Save" }).elements()).toHaveLength(0);
  });

  it("tells the demo visitor it cannot change the choice", async () => {
    pageState.data = {
      effectivePermissions: ["tenant.settings"],
      refusedAsDemoSubject: true,
    };

    await open();

    await expect
      .element(page.getByTestId("exercise-adjustment-read-only"))
      .toMatchTextContent("You cannot change this in the demo.");
    expect(page.getByRole("button", { name: "Save" }).elements()).toHaveLength(0);
  });

  it("is not offered on a share", async () => {
    pageState.data = { isShareHost: true };

    await render(ExerciseAdjustmentPicker);

    expect(
      page.getByRole("button", { name: "Select what counts as exercise" }).elements()
    ).toHaveLength(0);
  });

  it("shows an override named like exercise ticked, with the reason, and saves clearing it as an opt-out", async () => {
    remote.list = keywordList(false);
    await open();

    const box = page.getByRole("checkbox", { name: "Running" });
    await expect.element(box).toBeChecked();
    await expect.element(page.getByText("Counts as exercise because of its name.")).toBeVisible();

    await box.click();
    await page.getByRole("button", { name: "Save" }).click();

    await expect
      .poll(() => remote.saved)
      .toEqual([{ marked: [activity], notExercise: [running, gym] }]);
  });

  it("shows an opted-out override unticked, and ticking it again removes the opt-out", async () => {
    remote.list = keywordList(true);
    await open();

    const box = page.getByRole("checkbox", { name: "Running" });
    await expect.element(box).not.toBeChecked();
    await expect
      .element(page.getByText("Its name is like an exercise name, but it does not count.").first())
      .toBeVisible();

    await box.click();
    await page.getByRole("button", { name: "Save" }).click();

    await expect.poll(() => remote.saved).toEqual([{ marked: [activity], notExercise: [gym] }]);
  });

  it("starts the unsaved list from the rows that count by name as well as the suggested ones", async () => {
    remote.list = {
      ...unsaved,
      adjustments: [
        ...(unsaved.adjustments ?? []),
        {
          identity: running,
          uses: 1,
          suggested: false,
          marked: false,
          namedLikeExercise: true,
          notExercise: false,
          countsAsExercise: true,
        },
      ],
    };
    await open();

    await expect.element(page.getByRole("checkbox", { name: "Running" })).toBeChecked();
    await page.getByRole("button", { name: "Save" }).click();

    await expect.poll(() => remote.saved).toEqual([{ marked: [activity], notExercise: [] }]);
  });
});
