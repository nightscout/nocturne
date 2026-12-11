import { existsSync, readFileSync, writeFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";
import { readReport } from "@nocturne/charts/core";
import { makeGoal, makeTrajectoryRun } from "./goal-fixtures.js";
import {
  forCard,
  goalTrajectorySpec,
  MAX_TRAJECTORY_DAYS,
  trajectoryAhead,
  trajectoryRequest,
} from "./goal-trajectory-spec.js";

const FIXTURE = fileURLToPath(new URL("./goal-trajectory-spec.fixture.json", import.meta.url));
const DAY_MS = 86_400_000;
const now = Date.UTC(2026, 10, 29, 12);
const request = {
  goalId: "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa",
  dataset: "glucose_statistics",
  field: "timeInRangePercent",
  days: 14,
  since: now - 60 * DAY_MS,
};
const daysBack = (spec: ReturnType<typeof goalTrajectorySpec>) =>
  (now - Date.parse(spec.range.from)) / DAY_MS;

describe("a goal's trajectory spec", () => {
  // The API's GoalsIntegrationTests posts this file's spec, with its own goal and a range of the same length to now.
  it("is the spec the fixture holds, at the longest range, which the API's integration test runs", () => {
    const spec = goalTrajectorySpec({ ...request, since: now - 400 * DAY_MS }, now);
    if (process.env.UPDATE_FIXTURES === "1")
      writeFileSync(FIXTURE, `${JSON.stringify(spec, null, 2)}\n`);
    const fixture: unknown = existsSync(FIXTURE) ? JSON.parse(readFileSync(FIXTURE, "utf8")) : null;
    expect(fixture, "Out of date: rewrite it with UPDATE_FIXTURES=1").toEqual(spec);
    expect(Date.parse(spec.range.to) - Date.parse(spec.range.from)).toBe(
      MAX_TRAJECTORY_DAYS * DAY_MS
    );
  });

  it("draws the goal's fact over the goal's days each week as a line, and the goal's steps, on one track", () => {
    const [measure, goal] = goalTrajectorySpec(request, now).panels[0].tracks[0].layers;

    expect(measure).toMatchObject({
      dataset: {
        name: "rolling_figures",
        source: "glucose_statistics",
        windowDays: 14,
        every: "week",
      },
      mark: "line",
      bindings: { x: "time", y: ["timeInRangePercent"] },
    });
    expect(goal).toMatchObject({
      dataset: {
        name: "goals",
        goal: request.goalId,
        fact: { dataset: "glucose_statistics", field: "timeInRangePercent" },
      },
      mark: "steps",
      bindings: { y: ["timeInRangePercent"], reached: "reached" },
    });
  });

  it("runs from one window of the goal's days before the first step's start, to now", () => {
    expect(goalTrajectorySpec(request, now).range).toEqual({
      from: new Date(now - 74 * DAY_MS).toISOString(),
      to: new Date(now).toISOString(),
    });
  });

  it("starts no earlier than the longest range the datasets read", () => {
    expect(daysBack(goalTrajectorySpec({ ...request, since: now - 400 * DAY_MS }, now))).toBe(
      MAX_TRAJECTORY_DAYS
    );
    expect(daysBack(goalTrajectorySpec({ ...request, since: now - 180 * DAY_MS }, now))).toBe(
      MAX_TRAJECTORY_DAYS
    );
  });

  it("is at least four weeks long, for a goal set today", () => {
    expect(daysBack(goalTrajectorySpec({ ...request, since: now }, now))).toBe(28);
    expect(daysBack(goalTrajectorySpec({ ...request, days: 60, since: now }, now))).toBe(60);
  });

  it("reaches no further back for a goal with a long time to its due date: the time before the goal is not its own", () => {
    expect(daysBack(goalTrajectorySpec({ ...request, since: now - 10 * DAY_MS }, now))).toBe(28);
  });
});

describe("the request for a goal's trajectory", () => {
  it("names the goal, its fact and days, from the start of its first step", () => {
    const goal = makeGoal({ days: 30 });

    expect(trajectoryRequest(goal)).toEqual({
      goalId: goal.id,
      dataset: "glucose_statistics",
      field: "timeInRangePercent",
      days: 30,
      since: Date.parse("2026-08-10T09:00:00Z"),
    });
  });

  it("starts at the goal's own agreement, or where it was written, for a goal with no steps", () => {
    expect(trajectoryRequest(makeGoal({ steps: [] })).since).toBe(
      Date.parse("2026-11-14T09:00:00Z")
    );
    expect(trajectoryRequest(makeGoal({ steps: [], agreedAt: undefined })).since).toBe(
      Date.parse("2026-11-13T09:00:00Z")
    );
  });
});

describe("how far a goal's trajectory runs after now", () => {
  const past = 74 * DAY_MS;

  it("runs to a due date that is more than four weeks ahead and no further than the past shown", () => {
    expect(trajectoryAhead(now + 60 * DAY_MS, now, past)).toBe(60 * DAY_MS);
  });

  it("runs four weeks for a nearer or past due date, and for none", () => {
    expect(trajectoryAhead(now + 3 * DAY_MS, now, past)).toBe(28 * DAY_MS);
    expect(trajectoryAhead(now - 3 * DAY_MS, now, past)).toBe(28 * DAY_MS);
    expect(trajectoryAhead(undefined, now, past)).toBe(28 * DAY_MS);
  });

  it("runs no further than the past the chart shows, for a due date two years ahead", () => {
    expect(trajectoryAhead(now + 730 * DAY_MS, now, past)).toBe(past);
    expect(trajectoryAhead(now + 730 * DAY_MS, now, 183 * DAY_MS)).toBe(183 * DAY_MS);
  });

  it("is never longer than the past of any spec the page sends", () => {
    for (const since of [now, now - 10 * DAY_MS, now - 60 * DAY_MS, now - 400 * DAY_MS]) {
      const spec = goalTrajectorySpec({ ...request, since }, now);
      const shown = now - Date.parse(spec.range.from);
      for (const due of [undefined, now + 5 * DAY_MS, now + 92 * DAY_MS, now + 730 * DAY_MS])
        expect(trajectoryAhead(due, now, shown)).toBeLessThanOrEqual(shown);
    }
  });
});

describe("a goal's trajectory as the page's card shows it", () => {
  it("takes the panel's heading and its line of range away: the card has them", () => {
    const run = makeTrajectoryRun();
    Object.assign(run.result.panels[0], {
      title: "Rolling figures",
      context: "2026-10-26 to 2026-11-30. 4 points.",
    });

    const panel = forCard(readReport(run.result)!).panels[0];

    expect(panel.title).toBeUndefined();
    expect(panel.context).toBeUndefined();
    expect(panel.summary).toBe("Time in range each week, and the goal's steps.");
  });

  it("leaves every colour as the API gave it", () => {
    const read = readReport(makeTrajectoryRun().result)!;

    expect(forCard(read).panels[0].tracks).toEqual(read.panels[0].tracks);
  });
});
