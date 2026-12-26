import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import {
  ChartColor,
  GoalComparison,
  GoalOutcome,
  GoalUncheckableReason,
  PeopleColumn,
  PeopleSortColumn,
  PeopleSortDirection,
  TenantOverviewGoalsState,
  type GoalView,
  type TenantOverviewGoals,
  type TenantOverviewItem,
} from "@nocturne/api-client";
import { makeGoal, makeProgress } from "#lib/components/goals/goal-fixtures.js";
vi.mock("#lib/api/generated/flagRules.generated.remote.js", async (importOriginal) => ({
  ...(await importOriginal<object>()),
  getFlagRuleFacts: (await import("./flag-rule-fixtures.js")).flagRuleFactsQuery,
}));

import PeopleRoster from "./PeopleRoster.svelte";
import PersonGoals from "./PersonGoals.svelte";
import { DEFAULT_COLUMNS, withColumn } from "./people-columns.js";
import { makePerson, makeReview, makeReviewEntry, makeStatistics } from "./people-fixtures.js";
import type { ReviewDays, ReviewState } from "./review-lens.js";

const TIR = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";

/** Time in range at least 70% over 14 days: 54% now, 66% over the 14 days before. Not met. */
const missed = makeGoal({
  id: TIR,
  value: 70,
  progress: makeProgress({ value: 54, distance: -16, previousValue: 66, change: -12 }),
});

/** Time below range at most 4% over 14 days: 2.5% now. Met. */
const met = makeGoal({
  id: "cccccccc-cccc-4ccc-8ccc-cccccccccccc",
  field: "timeBelow",
  label: "Time below consensus range",
  color: ChartColor.GlucoseLow,
  scaleMax: 10,
  range: { high: 70, variesOverDay: false },
  comparison: GoalComparison.AtMost,
  value: 4,
  progress: makeProgress({
    outcome: GoalOutcome.Met,
    met: true,
    value: 2.5,
    distance: -1.5,
    previousValue: 3.5,
    change: -1,
  }),
});

function goalsOf(goals: GoalView[], over: Partial<TenantOverviewGoals> = {}): TenantOverviewGoals {
  return {
    state: TenantOverviewGoalsState.Judged,
    goals,
    met: 0,
    judged: 0,
    notJudged: 0,
    ...over,
  };
}

/** Five people, so the roster shows compact rows: the first with `goals`, the rest with no goals. */
function crowdWith(goals: TenantOverviewGoals | undefined): TenantOverviewItem[] {
  return [
    makePerson({ slug: "amy", goals }),
    ...["ben", "cat", "dan", "eve"].map((slug) => makePerson({ slug, goals: goalsOf([]) })),
  ];
}

function reviewOf(people: TenantOverviewItem[], days: ReviewDays = 14): ReviewState {
  return {
    status: "ready",
    days,
    refreshing: false,
    response: makeReview(
      people.map((person) =>
        makeReviewEntry(person, {
          statistics: makeStatistics({
            timeInRange: { ...makeStatistics().timeInRange, target: 62 },
          }),
        })
      )
    ),
  };
}

/** The Review lens's default columns, and the Goals column the viewer switches on. */
const WITH_GOALS = withColumn("review", DEFAULT_COLUMNS.review, PeopleColumn.Goals, true);

async function renderReview(goals: TenantOverviewGoals | undefined, days: ReviewDays = 14) {
  const people = crowdWith(goals);
  return render(PeopleRoster, {
    props: { people, review: reviewOf(people, days), columns: WITH_GOALS },
  });
}

const row = (name: string) => page.getByTestId("review-row").filter({ hasText: name }).first();

beforeEach(async () => {
  await page.viewport(1100, 900);
});

describe("the Review lens", () => {
  it("shows no Goals column until the viewer switches it on", async () => {
    const people = crowdWith(goalsOf([missed, met], { met: 1, judged: 2 }));
    await render(PeopleRoster, { props: { people, review: reviewOf(people, 14) } });

    await expect.element(row("Amy").getByTestId("review-bar")).toBeVisible();
    expect(page.getByRole("columnheader", { name: "Goals" }).elements()).toHaveLength(0);
    expect(page.getByTestId("review-goals").elements()).toHaveLength(0);
  });

  it("keeps the goals count in its own column where it is the first column shown and the period has no figures", async () => {
    const people = crowdWith(goalsOf([missed, met], { met: 1, judged: 2 }));
    const review: ReviewState = {
      status: "ready",
      days: 14,
      refreshing: false,
      response: makeReview(
        people.map((person) =>
          makeReviewEntry(person, {
            statistics: { reliability: { meetsReliabilityCriteria: false, daysOfData: 0 } },
          })
        )
      ),
    };
    await render(PeopleRoster, {
      props: { people, review, columns: [PeopleColumn.Goals, PeopleColumn.Gmi, PeopleColumn.Wear] },
    });

    const amy = row("Amy");
    const cells = [...amy.element().querySelectorAll(":scope > [role=cell]")];
    expect(cells[0]?.getAttribute("data-testid")).toBe("review-goals");
    expect(cells[1]?.getAttribute("aria-colspan")).toBe("2");
    await expect
      .element(amy.getByTestId("review-notice"))
      .toMatchTextContent("No readings in this period.");
  });

  it("names a Goals column", async () => {
    await renderReview(goalsOf([missed, met], { met: 1, judged: 2 }));

    await expect.element(page.getByRole("columnheader", { name: "Goals" })).toBeVisible();
  });

  it("sorts by goals not met from the heading, the most first, and marks a sort by goals met as its own", async () => {
    const people = crowdWith(goalsOf([missed, met], { met: 1, judged: 2 }));
    const onSort = vi.fn();
    const props = { people, review: reviewOf(people), columns: WITH_GOALS, onSort };
    const screen = await render(PeopleRoster, { props });
    const heading = page.getByRole("columnheader", { name: "Goals" });
    await expect.element(heading).not.toHaveAttribute("aria-sort");

    await page.getByRole("button", { name: "Goals, sort by goals not met" }).click();
    expect(onSort).toHaveBeenLastCalledWith({
      column: PeopleSortColumn.GoalsNotMet,
      direction: PeopleSortDirection.Descending,
    });

    await screen.rerender({
      ...props,
      sort: { column: PeopleSortColumn.GoalsMet, direction: PeopleSortDirection.Ascending },
    });
    await expect.element(heading).toHaveAttribute("aria-sort", "ascending");
  });

  it("states the met count in the Goals column, and leaves the time in ranges bar as it is", async () => {
    await renderReview(goalsOf([missed, met], { met: 1, judged: 2 }));

    const amy = row("Amy");
    await expect
      .element(amy.getByRole("img", { name: "1 of 2 goals met." }))
      .toMatchTextContent("1 of 2");
    await expect.element(amy.getByTestId("review-bar")).toBeVisible();
    expect(amy.getByTestId("goal-pin").elements()).toHaveLength(0);
    expect(amy.getByText("54%").elements()).toHaveLength(0);
  });

  it("says that each goal uses its own days, on the column and on the count", async () => {
    await renderReview(goalsOf([missed, met], { met: 1, judged: 2 }), 30);
    const note = "Each goal uses its own number of days, not the period of this list.";

    await expect
      .element(page.getByRole("columnheader", { name: "Goals" }))
      .toHaveAttribute("title", note);
    const count = row("Amy").getByRole("img", { name: `1 of 2 goals met. ${note}` });
    await expect.element(count).toBeVisible();
    await expect.element(count).toHaveAttribute("title", note);
  });

  it("keeps the goals count beside the notice of a period that has no figures", async () => {
    const people = crowdWith(goalsOf([missed, met], { met: 1, judged: 2 }));
    const review: ReviewState = {
      status: "ready",
      days: 14,
      refreshing: false,
      response: makeReview(
        people.map((person) =>
          makeReviewEntry(person, {
            statistics: {
              timeInRange: undefined,
              gmi: undefined,
              coefficientOfVariation: undefined,
              cgmActivePercent: undefined,
              timeInRangeChange: undefined,
              reliability: { meetsReliabilityCriteria: false, daysOfData: 0 },
            },
          })
        )
      ),
    };
    await render(PeopleRoster, { props: { people, review, columns: WITH_GOALS } });

    const amy = row("Amy");
    const notice = amy.getByTestId("review-notice");
    await expect.element(notice).toMatchTextContent("No readings in this period.");
    expect(notice.element().closest("[role=cell]")?.getAttribute("aria-colspan")).toBe(
      String(WITH_GOALS.indexOf(PeopleColumn.Goals))
    );
    const spanned = [...amy.element().querySelectorAll(":scope > [role=cell]")].reduce(
      (sum, cell) => sum + Number(cell.getAttribute("aria-colspan") ?? 1),
      0
    );
    expect(spanned, "the row's cells span every column the headings name").toBe(WITH_GOALS.length);
    await expect.element(amy.getByRole("img", { name: /^1 of 2 goals met\./ })).toBeVisible();
    await expect.element(row("Ben").getByTestId("goals-count")).toMatchTextContent("None set");
  });

  it("says None set for a person with no goals", async () => {
    await renderReview(goalsOf([missed], { judged: 1 }));

    const ben = row("Ben");
    await expect.element(ben.getByTestId("review-bar")).toBeVisible();
    await expect.element(ben.getByTestId("goals-count")).toMatchTextContent("None set");
  });

  it("keeps the met count of the goals' own days on a period of other days", async () => {
    await renderReview(goalsOf([missed], { judged: 1 }), 30);

    await expect.element(row("Amy").getByRole("img", { name: "0 of 1 goal met." })).toBeVisible();
  });

  it("counts a goal with no judgement apart from the met count", async () => {
    const unchecked = makeGoal({
      id: "dddddddd-dddd-4ddd-8ddd-dddddddddddd",
      field: "timeBelowOwnRange",
      progress: undefined,
      uncheckable: GoalUncheckableReason.MissingScope,
      missingScope: "therapy.read",
    });
    await renderReview(goalsOf([missed, met, unchecked], { met: 1, judged: 2, notJudged: 1 }));

    const amy = row("Amy");
    await expect
      .element(amy.getByRole("img", { name: "1 of 2 goals met. 1 goal is not judged." }))
      .toBeVisible();
    await expect
      .element(amy.getByTestId("goals-not-judged"))
      .toHaveAttribute("title", "1 goal is not judged");
  });

  it("says Not judged when no goal has a judgement", async () => {
    const thin = {
      ...missed,
      progress: makeProgress({ outcome: GoalOutcome.TooLittleData, coverage: 40 }),
    };
    await renderReview(goalsOf([thin], { notJudged: 1 }));

    await expect.element(row("Amy").getByTestId("goals-count")).toMatchTextContent("Not judged");
  });

  it("shows the goals as loading while the API reads the figures", async () => {
    const waiting = { ...missed, progress: undefined };
    await renderReview(
      goalsOf([waiting], { state: TenantOverviewGoalsState.Pending, notJudged: 1 })
    );

    await expect.element(row("Amy").getByText("Loading goals")).toBeInTheDocument();
  });

  it("shows no figure for goals that did not load", async () => {
    await renderReview(
      goalsOf([{ ...missed, progress: undefined }], {
        state: TenantOverviewGoalsState.Failed,
        notJudged: 1,
      })
    );

    await expect
      .element(row("Amy").getByTestId("goals-count"))
      .toHaveAttribute("data-kind", "failed");
  });

  it("uses no outcome or severity colour for a missed goal", async () => {
    await renderReview(goalsOf([missed, met], { met: 1, judged: 2 }));

    const cell = row("Amy").getByTestId("review-goals");
    await expect.element(cell).toBeVisible();
    const classes = [cell.element(), ...cell.element().querySelectorAll("*")].map(
      (node) => node.getAttribute("class") ?? ""
    );
    expect(classes.join(" ")).not.toMatch(
      /destructive|warn|danger|glucose-|text-red|text-green|success/
    );
  });

  it("states the goals count on a narrow screen with its label", async () => {
    await page.viewport(390, 800);
    await renderReview(goalsOf([missed, met], { met: 1, judged: 2 }));

    const cell = row("Amy").getByTestId("review-goals");
    await expect.element(cell.getByText("Goals", { exact: true })).toBeVisible();
    await expect.element(cell.getByText("1 of 2")).toBeVisible();
  });

  it("says None set on a narrow screen for a person with no goals", async () => {
    await page.viewport(390, 800);
    await renderReview(goalsOf([missed], { judged: 1 }));

    await expect
      .element(row("Ben").getByTestId("review-goals").getByText("None set"))
      .toBeVisible();
  });

  it("shows a failure, not a blank, for a person whose reads failed", async () => {
    await renderReview(goalsOf([], { state: TenantOverviewGoalsState.Failed }));

    await expect
      .element(row("Amy").getByTestId("goals-count"))
      .toHaveAttribute("data-kind", "failed");
  });
});

describe("the person panel's goals", () => {
  it("lists each goal with its value, distance and change", async () => {
    await render(PersonGoals, { props: { goals: goalsOf([missed, met], { met: 1, judged: 2 }) } });

    const goals = page.getByTestId("person-goal");
    expect(goals.elements()).toHaveLength(2);
    await expect.element(goals.nth(0)).toMatchTextContent("Time in consensus range");
    await expect.element(goals.nth(0)).toMatchTextContent("At least 70%");
    await expect.element(goals.nth(0).getByTestId("goal-figure")).toMatchTextContent(/^54$/);
    await expect
      .element(goals.nth(0).getByTestId("goal-standing"))
      .toMatchTextContent(/^Not met, 16 points below · Down 12 points$/);
    await expect
      .element(goals.nth(0))
      .toMatchTextContent("16 points below the goal. Down 12 points from the previous 14 days.");
    await expect
      .element(goals.nth(0).getByTestId("goal-pin"))
      .toHaveAttribute("data-head", "hollow");
    await expect.element(goals.nth(1)).toMatchTextContent("At most 4%");
    await expect.element(goals.nth(1).getByTestId("goal-figure")).toMatchTextContent(/^2\.5$/);
    await expect
      .element(goals.nth(1).getByTestId("goal-standing"))
      .toMatchTextContent(/^Met · Down 1 point$/);
    await expect
      .element(goals.nth(1).getByTestId("goal-pin"))
      .toHaveAttribute("data-head", "filled");
    await expect.element(page.getByRole("img", { name: "1 of 2 goals met." })).toBeVisible();
  });

  it("says that the goals did not load, not None set, for a read that failed with no goals", async () => {
    await render(PersonGoals, {
      props: { goals: goalsOf([], { state: TenantOverviewGoalsState.Failed }) },
    });

    await expect.element(page.getByText("The goals did not load.")).toBeVisible();
    expect(page.getByText("None set").elements()).toHaveLength(0);
  });

  it("says None set for a person with no goals", async () => {
    await render(PersonGoals, { props: { goals: goalsOf([]) } });

    await expect.element(page.getByText("None set")).toBeVisible();
    expect(page.getByTestId("person-goal").elements()).toHaveLength(0);
  });

  it("shows a 24-hour reader no goal progress, with the reason stated once", async () => {
    const limited = (goal: GoalView): GoalView => ({
      ...goal,
      progress: undefined,
      uncheckable: GoalUncheckableReason.HistoryLimited,
    });
    await render(PersonGoals, {
      props: { goals: goalsOf([limited(missed), limited(met)], { notJudged: 2 }) },
    });

    await expect
      .element(page.getByTestId("person-goals-limited"))
      .toMatchTextContent("24 hours only. Progress over a period is not available.");
    expect(page.getByText("24 hours only.", { exact: false }).elements()).toHaveLength(1);
    expect(page.getByTestId("person-goal").elements()).toHaveLength(2);
    expect(page.getByTestId("goal-standing").elements()).toHaveLength(0);
    expect(page.getByTestId("goal-pin-fill").elements()).toHaveLength(0);
    expect(page.getByTestId("goals-count").elements()).toHaveLength(0);
    await expect
      .element(page.getByTestId("goal-pin").first())
      .toHaveAttribute("data-head", "dashed");
    await expect
      .element(page.getByTestId("person-goal").first())
      .toMatchTextContent("At least 70%");
  });

  it("shows a reader without a fact's scope no progress for that goal, and the progress of the others", async () => {
    const unchecked = makeGoal({
      id: "dddddddd-dddd-4ddd-8ddd-dddddddddddd",
      field: "timeBelowOwnRange",
      label: "Time below own range",
      range: undefined,
      progress: undefined,
      uncheckable: GoalUncheckableReason.MissingScope,
      missingScope: "therapy.read",
    });
    await render(PersonGoals, {
      props: { goals: goalsOf([missed, unchecked], { judged: 1, notJudged: 1 }) },
    });

    const goals = page.getByTestId("person-goal");
    await expect.element(goals.nth(0).getByTestId("goal-figure")).toMatchTextContent(/^54$/);
    await expect
      .element(goals.nth(1).getByTestId("goal-standing"))
      .toMatchTextContent("Progress is not available.");
    expect(goals.nth(1).getByTestId("goal-figure").elements()).toHaveLength(0);
    expect(goals.nth(1).getByTestId("goal-pin-fill").elements()).toHaveLength(0);
    await expect
      .element(page.getByTestId("goals-not-judged"))
      .toMatchTextContent("1 goal is not judged");
  });

  it("says the progress is loading while the API reads the figures, and that it did not load when it failed", async () => {
    const waiting = { ...missed, progress: undefined };
    const view = await render(PersonGoals, {
      props: {
        goals: goalsOf([waiting], { state: TenantOverviewGoalsState.Pending, notJudged: 1 }),
      },
    });
    await expect.element(page.getByText("Loading progress…")).toBeVisible();

    await view.rerender({
      goals: goalsOf([waiting], { state: TenantOverviewGoalsState.Failed, notJudged: 1 }),
    });
    await expect.element(page.getByText("The progress did not load.")).toBeVisible();
  });

  it("states too little data and a previous period with too little data, never as met or not met", async () => {
    const thin = {
      ...missed,
      progress: makeProgress({
        outcome: GoalOutcome.TooLittleData,
        value: 54,
        coverage: 40,
        change: undefined,
      }),
    };
    await render(PersonGoals, { props: { goals: goalsOf([thin], { notJudged: 1 }) } });

    await expect
      .element(page.getByTestId("goal-standing"))
      .toMatchTextContent(/^Too little data, 40% covered$/);
    await expect
      .element(page.getByTestId("person-goal"))
      .toMatchTextContent("Too little data. The sensor data covers 40% of the last 14 days.");
    expect(page.getByTestId("person-goal").element().textContent).not.toMatch(/Met|Not met/);
    await expect.element(page.getByTestId("goal-pin")).toHaveAttribute("data-head", "dashed");
  });

  it("opens each goal on the person's own Goals page", async () => {
    await render(PersonGoals, {
      props: {
        goals: goalsOf([missed, met], { met: 1, judged: 2 }),
        siteHref: "https://amy.nocturne.test/",
      },
    });

    const links = page.getByTestId("person-goal-link");
    expect(links.elements()).toHaveLength(2);
    await expect
      .element(links.nth(0))
      .toHaveAttribute("href", `https://amy.nocturne.test/goals?goal=${missed.id}`);
    await expect
      .element(links.nth(1))
      .toHaveAttribute("href", `https://amy.nocturne.test/goals?goal=${met.id}`);
  });

  it("links no goal for a person with no site to open", async () => {
    await render(PersonGoals, { props: { goals: goalsOf([missed], { judged: 1 }) } });

    await expect.element(page.getByTestId("person-goal")).toBeVisible();
    expect(page.getByTestId("person-goal-link").elements()).toHaveLength(0);
  });

  it("says the reader has no access when the read carries no goals", async () => {
    await render(PersonGoals, { props: { goals: undefined } });

    await expect
      .element(page.getByText("You do not have access to this person's reports."))
      .toBeVisible();
  });
});
