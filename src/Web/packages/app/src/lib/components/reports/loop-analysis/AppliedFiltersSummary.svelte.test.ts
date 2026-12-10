import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it } from "vitest";
import { DayOfWeek } from "#lib/api/index.js";
import AppliedFiltersSummary from "./AppliedFiltersSummary.svelte";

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
    await expect
      .element(summary)
      .toHaveTextContent(
        /Time not used: Exercise and Time not in closed loop\./
      );
    await expect.element(summary).not.toHaveTextContent(/Illness/);
  });

  it("says nothing when every day of every profile is used", async () => {
    render(AppliedFiltersSummary, {
      props: {
        applied: {
          days: Object.values(DayOfWeek).filter(
            (d) => typeof d === "number"
          ) as DayOfWeek[],
        },
      },
    });

    expect(
      page.getByTestId("loop-analysis-applied-filters").elements()
    ).toHaveLength(0);
  });

  it("names what the response counted as exercise when exercise time is not used", async () => {
    render(AppliedFiltersSummary, {
      props: {
        applied: { days: [], excludeExercise: true },
        exercise: { markedTemporaryTargets: 2, markedOverrides: 1 },
      },
    });

    await expect
      .element(page.getByTestId("loop-analysis-exercise-definition"))
      .toHaveTextContent(
        /Exercise is the time of exercise records from connected apps and devices, overrides with an exercise word in the name, 2 marked temporary targets,? and 1 marked override\./
      );
  });

  it("says how many overrides with an exercise word were cleared", async () => {
    render(AppliedFiltersSummary, {
      props: {
        applied: { days: [], excludeExercise: true },
        exercise: {
          markedTemporaryTargets: 0,
          markedOverrides: 0,
          clearedOverrides: 2,
        },
      },
    });

    await expect
      .element(page.getByTestId("loop-analysis-exercise-definition"))
      .toHaveTextContent(
        /2 overrides with an exercise word in the name are cleared and do not count\./
      );
  });

  it("claims no marked items for a response that applied none, as a share's does", async () => {
    render(AppliedFiltersSummary, {
      props: {
        applied: { days: [], excludeExercise: true },
        exercise: { markedTemporaryTargets: 0, markedOverrides: 0 },
      },
    });

    const line = page.getByTestId("loop-analysis-exercise-definition");
    await expect
      .element(line)
      .toHaveTextContent(
        /Exercise is the time of exercise records from connected apps and devices and overrides with an exercise word in the name\./
      );
    await expect.element(line).not.toHaveTextContent(/marked/);
  });

  it("does not name what counts as exercise when exercise time is used", async () => {
    render(AppliedFiltersSummary, {
      props: {
        applied: { days: [], excludeExercise: false, excludeOpenLoop: true },
        exercise: { markedTemporaryTargets: 2, markedOverrides: 0 },
      },
    });

    expect(
      page.getByTestId("loop-analysis-exercise-definition").elements()
    ).toHaveLength(0);
  });
});
