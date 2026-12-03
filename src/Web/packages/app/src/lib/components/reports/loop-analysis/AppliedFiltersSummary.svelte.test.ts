import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it, vi } from "vitest";
import { DayOfWeek, type ExerciseAdjustmentList } from "#lib/api/index.js";
import AppliedFiltersSummary from "./AppliedFiltersSummary.svelte";

const exercise = vi.hoisted(() => ({ list: undefined as ExerciseAdjustmentList | undefined }));

vi.mock("#lib/api/generated/exerciseAdjustments.generated.remote.js", () => ({
  getExerciseAdjustments: () => ({ current: exercise.list, error: undefined, loading: false }),
  saveExerciseAdjustments: async () => ({}),
}));

describe("AppliedFiltersSummary", () => {
  it("states the weekdays, the profile and the time left out, as the API applied them", async () => {
    render(AppliedFiltersSummary, {
      props: {
        applied: {
          days: [DayOfWeek.Monday, DayOfWeek.Tuesday],
          profileName: "Weekday",
          excludeExercise: true,
          excludeOpenLoop: true,
          excludeIllness: false,
        },
      },
    });

    const summary = page.getByTestId("loop-analysis-applied-filters");
    await expect.element(summary).toHaveTextContent(/Days: Mon and Tue\./);
    await expect.element(summary).toHaveTextContent(/Profile: Weekday\./);
    await expect.element(summary).toHaveTextContent(/Time not used: Exercise and Time not in closed loop\./);
    await expect.element(summary).not.toHaveTextContent(/Illness/);
  });

  it("says nothing when every day of every profile is used", async () => {
    render(AppliedFiltersSummary, {
      props: { applied: { days: Object.values(DayOfWeek).filter((d) => typeof d === "number") as DayOfWeek[] } },
    });

    expect(page.getByTestId("loop-analysis-applied-filters").elements()).toHaveLength(0);
  });

  it("names what counts as exercise when exercise time is not used", async () => {
    exercise.list = { saved: true, markedTemporaryTargets: 2, markedOverrides: 1, adjustments: [] };
    render(AppliedFiltersSummary, { props: { applied: { days: [], excludeExercise: true } } });

    await expect
      .element(page.getByTestId("loop-analysis-exercise-definition"))
      .toHaveTextContent(/Exercise is the time of exercise entries, 2 marked temporary targets,? and 1 marked override\./);
    exercise.list = undefined;
  });

  it("does not name what counts as exercise when exercise time is used", async () => {
    exercise.list = { saved: true, markedTemporaryTargets: 2, markedOverrides: 0, adjustments: [] };
    render(AppliedFiltersSummary, { props: { applied: { days: [], excludeIllness: true } } });

    await expect.element(page.getByTestId("loop-analysis-applied-filters")).toBeInTheDocument();
    expect(page.getByTestId("loop-analysis-exercise-definition").elements()).toHaveLength(0);
    exercise.list = undefined;
  });
});
