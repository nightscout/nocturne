import { describe, expect, it } from "vitest";
import {
  GoalOutcome,
  GoalUncheckableReason,
  TenantOverviewGoalsState,
  type GoalView,
  type TenantOverviewGoals,
} from "@nocturne/api-client";
import { makeGoal, makeProgress } from "#lib/components/goals/goal-fixtures.js";
import {
  allHistoryLimited,
  goalsCount,
  goalsCountLabel,
  goalsPending,
  notJudgedLabel,
  ownDaysNote,
  rowsForGoals,
} from "./person-goals.svelte.js";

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

describe("goalsPending", () => {
  it("is true only while the API is still reading the person's goals", () => {
    const goals = [makeGoal({ progress: undefined })];

    expect(
      goalsPending({ goals: goalsOf(goals, { state: TenantOverviewGoalsState.Pending }) })
    ).toBe(true);
    expect(
      goalsPending({ goals: goalsOf(goals, { state: TenantOverviewGoalsState.Failed }) })
    ).toBe(false);
    expect(goalsPending({ goals: goalsOf(goals) })).toBe(false);
    expect(goalsPending({})).toBe(false);
    expect(goalsPending(undefined)).toBe(false);
  });
});

describe("rowsForGoals", () => {
  const people = [
    { slug: "amy", displayName: "Amy" },
    { slug: "ben", goals: goalsOf([]) },
  ];

  it("gives every person the pending goals the API gives for a read it has not finished, where goals are wanted and the rows were read without them", () => {
    const listed = rowsForGoals(people, true, false);

    expect(listed.map((person) => person.slug)).toEqual(["amy", "ben"]);
    expect(listed.map((person) => goalsCount(person.goals))).toEqual([
      { kind: "loading" },
      { kind: "loading" },
    ]);
    expect(listed.every(goalsPending)).toBe(true);
    expect(people[0].goals).toBeUndefined();
  });

  it("lists the rows as they are where they were read with goals, so a reader with none stays absent", () => {
    expect(rowsForGoals(people, true, true)).toBe(people);
  });

  it("lists the rows as they are where goals are not wanted", () => {
    expect(rowsForGoals(people, false, false)).toBe(people);
    expect(rowsForGoals(people, false, true)).toBe(people);
  });
});

describe("goalsCount", () => {
  it("is absent when the read carries no goals", () => {
    expect(goalsCount(undefined)).toEqual({ kind: "absent" });
    expect(goalsCount(null)).toEqual({ kind: "absent" });
  });

  it("is loading while the API is still reading the figures, and failed when it could not", () => {
    const goals = [makeGoal({ progress: undefined })];

    expect(
      goalsCount(goalsOf(goals, { state: TenantOverviewGoalsState.Pending, notJudged: 1 }))
    ).toEqual({ kind: "loading" });
    expect(
      goalsCount(goalsOf(goals, { state: TenantOverviewGoalsState.Failed, notJudged: 1 }))
    ).toEqual({ kind: "failed" });
  });

  it("is none for a person with no goals", () => {
    expect(goalsCount(goalsOf([]))).toEqual({ kind: "none" });
  });

  it("takes the met count and the judged count from the API, and counts the rest apart", () => {
    const goals = [makeGoal({ id: "a" }), makeGoal({ id: "b" }), makeGoal({ id: "c" })];

    expect(goalsCount(goalsOf(goals, { met: 2, judged: 3 }))).toEqual({
      kind: "counted",
      met: 2,
      judged: 3,
      notJudged: 0,
    });
    expect(goalsCount(goalsOf(goals, { met: 1, judged: 2, notJudged: 1 }))).toEqual({
      kind: "counted",
      met: 1,
      judged: 2,
      notJudged: 1,
    });
  });

  it("is not judged when no goal has a judgement", () => {
    const goal = makeGoal({ progress: makeProgress({ outcome: GoalOutcome.TooLittleData }) });

    expect(goalsCount(goalsOf([goal], { notJudged: 1 }))).toEqual({
      kind: "not-judged",
      notJudged: 1,
    });
  });
});

describe("the words of a count", () => {
  it("says how many are met of the goals judged, and how many are not judged", () => {
    expect(goalsCountLabel({ kind: "counted", met: 2, judged: 3, notJudged: 0 })).toBe(
      "2 of 3 goals met."
    );
    expect(goalsCountLabel({ kind: "counted", met: 1, judged: 1, notJudged: 2 })).toBe(
      "1 of 1 goal met. 2 goals are not judged."
    );
    expect(notJudgedLabel(1)).toBe("1 goal is not judged");
  });

  it("says beside a review period that each goal has its own days", () => {
    expect(ownDaysNote()).toBe(
      "Each goal uses its own number of days, not the period of this list."
    );
  });
});

describe("allHistoryLimited", () => {
  const limited = makeGoal({
    id: "a",
    progress: undefined,
    uncheckable: GoalUncheckableReason.HistoryLimited,
  });

  it("is true only when the 24-hour limit keeps the reader from every goal", () => {
    expect(allHistoryLimited([limited, { ...limited, id: "b" }])).toBe(true);
    expect(allHistoryLimited([limited, makeGoal({ id: "b" })])).toBe(false);
    expect(allHistoryLimited([])).toBe(false);
  });
});
