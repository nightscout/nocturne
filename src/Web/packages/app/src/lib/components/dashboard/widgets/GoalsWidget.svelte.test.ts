import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { page as pageState } from "$app/state";
import { ChartColor, GoalComparison, GoalState, type GoalsResponse } from "@nocturne/api-client";
import { makeGoal, makeGoals, makeProgress } from "#lib/components/goals/goal-fixtures.js";

const goals = $state<{ data: GoalsResponse | undefined; error: unknown }>({
  data: undefined,
  error: undefined,
});

vi.mock("#lib/api/generated/goals.generated.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getGoals: () => remoteQuery(() => goals.data, { error: () => goals.error }),
  };
});

import GoalsWidget from "./GoalsWidget.svelte";

const TIR = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
const TBR = "cccccccc-cccc-4ccc-8ccc-cccccccccccc";
const CV = "dddddddd-dddd-4ddd-8ddd-dddddddddddd";
const PROPOSED = "eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee";

const threeGoals = () => [
  makeGoal({ id: TIR }),
  makeGoal({
    id: TBR,
    field: "timeBelow",
    label: "Time below consensus range",
    color: ChartColor.GlucoseLow,
    range: { high: 70, variesOverDay: false },
    comparison: GoalComparison.AtMost,
    value: 4,
    progress: makeProgress({ value: 2.8, distance: undefined, change: -0.1 }),
  }),
  makeGoal({
    id: CV,
    field: "cv",
    label: "CV",
    range: undefined,
    comparison: GoalComparison.AtMost,
    value: 36,
    progress: makeProgress({ value: 33.5, change: 0 }),
  }),
  makeGoal({ id: PROPOSED, state: GoalState.Proposed, label: "Time above consensus range" }),
];

const slide = () => page.getByTestId("goals-widget-slide");
const position = () => page.getByTestId("goals-widget-position");

beforeEach(() => {
  pageState.data = { user: { subjectId: "viewer" }, effectivePermissions: ["reports.read"] };
  goals.data = makeGoals(threeGoals());
  goals.error = undefined;
});

afterEach(() => {
  vi.useRealTimers();
  pageState.data = {};
});

describe("the Goals widget", () => {
  it("shows the first goal in force, and counts only goals in force", async () => {
    await render(GoalsWidget);
    await expect.element(slide()).toMatchTextContent("Time in consensus range");
    await expect.element(position()).toMatchTextContent("1 of 3");
    await expect.element(slide()).toMatchTextContent("At least 60%, last 14 days");
    expect(page.getByTestId("goals-widget-dots").getByRole("button").all()).toHaveLength(3);
  });

  it("opens the shown goal on the Goals page", async () => {
    await render(GoalsWidget);
    await expect
      .element(page.getByTestId("goals-widget-link"))
      .toHaveAttribute("href", `/goals?goal=${TIR}`);
    await page.getByRole("button", { name: "Next goal" }).click();
    await expect
      .element(page.getByTestId("goals-widget-link"))
      .toHaveAttribute("href", `/goals?goal=${TBR}`);
  });

  it("moves with the arrows, round from the last goal to the first and back", async () => {
    await render(GoalsWidget);
    const next = page.getByRole("button", { name: "Next goal" });
    const previous = page.getByRole("button", { name: "Previous goal" });

    await next.click();
    await expect.element(slide()).toMatchTextContent("Time below consensus range");
    await next.click();
    await expect.element(slide()).toMatchTextContent("CV");
    await next.click();
    await expect.element(position()).toMatchTextContent("1 of 3");
    await previous.click();
    await expect.element(position()).toMatchTextContent("3 of 3");
  });

  it("shows the goal of the dot the reader picks, and marks that dot as current", async () => {
    await render(GoalsWidget);
    const dot = page.getByRole("button", { name: "Show goal 3: CV" });
    await dot.click();
    await expect.element(slide()).toMatchTextContent("CV");
    await expect.element(dot).toHaveAttribute("aria-current", "true");
    await expect
      .element(page.getByRole("button", { name: /^Show goal 1:/ }))
      .not.toHaveAttribute("aria-current");
  });

  it("moves with the arrow keys", async () => {
    await render(GoalsWidget);
    await page
      .getByRole("button", { name: "Show goal 1: Time in consensus range, 70–180 mg/dL" })
      .click();
    await userEvent.keyboard("{ArrowRight}");
    await expect.element(position()).toMatchTextContent("2 of 3");
    await userEvent.keyboard("{ArrowLeft}{ArrowLeft}");
    await expect.element(position()).toMatchTextContent("3 of 3");
  });

  it("never moves on its own", async () => {
    vi.useFakeTimers();
    await render(GoalsWidget);
    await expect.element(position()).toMatchTextContent("1 of 3");
    await vi.advanceTimersByTimeAsync(60_000);
    vi.useRealTimers();
    await expect.element(position()).toMatchTextContent("1 of 3");
    await expect.element(slide()).toMatchTextContent("Time in consensus range");
  });

  it("shows no arrows or dots for a single goal", async () => {
    goals.data = makeGoals([makeGoal({ id: TIR })]);
    await render(GoalsWidget);
    await expect.element(slide()).toMatchTextContent("Time in consensus range");
    expect(page.getByRole("button", { name: "Next goal" }).query()).toBeNull();
    expect(page.getByTestId("goals-widget-dots").query()).toBeNull();
  });

  it("offers to add a goal when none is in force", async () => {
    goals.data = makeGoals([makeGoal({ id: PROPOSED, state: GoalState.Proposed })]);
    await render(GoalsWidget);
    const empty = page.getByTestId("goals-widget-empty");
    await expect.element(empty).toMatchTextContent("No goals in force.");
    await expect
      .element(empty.getByRole("link", { name: "Add a goal" }))
      .toHaveAttribute("href", "/goals");
  });

  it("does not read goals for a reader without reports.read, or with no account", async () => {
    pageState.data = { user: { subjectId: "viewer" }, effectivePermissions: ["glucose.read"] };
    const { unmount } = await render(GoalsWidget);
    await expect
      .element(page.getByTestId("goals-widget-unavailable"))
      .toMatchTextContent("Goals are not available on this page.");
    unmount();

    pageState.data = { effectivePermissions: ["reports.read"] };
    await render(GoalsWidget);
    await expect.element(page.getByTestId("goals-widget-unavailable")).toBeVisible();
  });
});
