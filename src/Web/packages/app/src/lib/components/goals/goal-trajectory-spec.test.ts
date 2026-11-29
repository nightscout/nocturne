import { existsSync, readFileSync, writeFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";
import { readReport } from "@nocturne/charts/core";
import { makeTrajectoryRun } from "./goal-fixtures.js";
import { goalTrajectorySpec, inGoalInk, MAX_TRAJECTORY_DAYS, trajectoryEnd } from "./goal-trajectory-spec.js";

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

describe("a goal's trajectory spec", () => {
  // The API's GoalsIntegrationTests runs this file's spec, with its own goal and range, through POST /reports/custom/run.
  it("is the spec the fixture holds, which the API's integration test runs", () => {
    const spec = goalTrajectorySpec(request, now);
    if (process.env.UPDATE_FIXTURES === "1") writeFileSync(FIXTURE, `${JSON.stringify(spec, null, 2)}\n`);
    const fixture: unknown = existsSync(FIXTURE) ? JSON.parse(readFileSync(FIXTURE, "utf8")) : null;
    expect(fixture, "Out of date: rewrite it with UPDATE_FIXTURES=1").toEqual(spec);
  });

  it("draws the goal's fact over the goal's days each week as a line, and the goal's steps, on one track", () => {
    const [measure, goal] = goalTrajectorySpec(request, now).panels[0].tracks[0].layers;

    expect(measure).toMatchObject({
      dataset: { name: "rolling_figures", source: "glucose_statistics", windowDays: 14, every: "week" },
      mark: "line",
      bindings: { x: "time", y: ["timeInRangePercent"] },
    });
    expect(goal).toMatchObject({
      dataset: { name: "goals", goal: request.goalId, fact: { dataset: "glucose_statistics", field: "timeInRangePercent" } },
      mark: "steps",
      bindings: { y: ["timeInRangePercent"], reached: "reached" },
    });
  });

  it("runs from the first step's start to now", () => {
    expect(goalTrajectorySpec(request, now).range).toEqual({
      from: new Date(now - 60 * DAY_MS).toISOString(),
      to: new Date(now).toISOString(),
    });
  });

  it("starts no earlier than the longest range the datasets read", () => {
    const spec = goalTrajectorySpec({ ...request, since: now - 400 * DAY_MS }, now);

    expect(spec.range.from).toBe(new Date(now - MAX_TRAJECTORY_DAYS * DAY_MS).toISOString());
  });

  it("reaches back at least four weeks, the least time the chart shows after now", () => {
    const spec = goalTrajectorySpec({ ...request, since: now }, now);

    expect(spec.range.from).toBe(new Date(now - 28 * DAY_MS).toISOString());
  });

  it("reaches back at least one window of the goal's days", () => {
    const spec = goalTrajectorySpec({ ...request, days: 60, since: now }, now);

    expect(spec.range.from).toBe(new Date(now - 60 * DAY_MS).toISOString());
  });

  it("reaches back as far as the due date is ahead, so the measured line is not a stub beside the time after now", () => {
    const spec = goalTrajectorySpec({ ...request, since: now - 10 * DAY_MS, dueOn: now + 92 * DAY_MS }, now);

    expect(spec.range.from).toBe(new Date(now - 92 * DAY_MS).toISOString());
  });

  it("keeps to the longest range for a due date further ahead than it", () => {
    const spec = goalTrajectorySpec({ ...request, since: now, dueOn: now + 300 * DAY_MS }, now);

    expect(spec.range.from).toBe(new Date(now - MAX_TRAJECTORY_DAYS * DAY_MS).toISOString());
  });
});

describe("where a goal's trajectory ends", () => {
  it("is the due date when that is more than four weeks after now", () => {
    expect(trajectoryEnd(now + 92 * DAY_MS, now)).toBe(now + 92 * DAY_MS);
  });

  it("is four weeks after now for a nearer or past due date, and for none", () => {
    expect(trajectoryEnd(now + 3 * DAY_MS, now)).toBe(now + 28 * DAY_MS);
    expect(trajectoryEnd(now - 3 * DAY_MS, now)).toBe(now + 28 * DAY_MS);
    expect(trajectoryEnd(undefined, now)).toBe(now + 28 * DAY_MS);
  });
});

describe("a goal's trajectory in the page's ink", () => {
  const layersOf = (result: unknown) => inGoalInk(readReport(result)!).panels[0].tracks[0].layers;
  const colorOf = (layer: ReturnType<typeof layersOf>[number]) =>
    layer.fields.find((field) => field.name === "timeInRangePercent")?.color;

  it("gives the goal's steps no colour, so they take foreground ink, and keeps the measure's own colour", () => {
    const [measure, goal] = layersOf(makeTrajectoryRun().result);

    expect(colorOf(measure)).toBe("glucose-in-range");
    expect(colorOf(goal)).toBeUndefined();
    expect(goal.rows).toHaveLength(2);
  });

  it("draws the line of a fact with no colour in muted ink", () => {
    const run = makeTrajectoryRun();
    for (const layer of run.result.panels[0].tracks[0].layers) for (const field of layer.fields) delete field.color;

    const [measure, goal] = layersOf(run.result);

    expect(colorOf(measure)).toBe("muted-foreground");
    expect(colorOf(goal)).toBeUndefined();
  });

  it("takes the panel's heading and its line of range away: the card has them", () => {
    const run = makeTrajectoryRun();
    Object.assign(run.result.panels[0], { title: "Rolling figures", context: "2026-10-26 to 2026-11-30. 4 points." });

    const panel = inGoalInk(readReport(run.result)!).panels[0];

    expect(panel.title).toBeUndefined();
    expect(panel.context).toBeUndefined();
    expect(panel.summary).toBe("Time in range each week, and the goal's steps.");
  });

  it("leaves any other layer as it is", () => {
    const run = makeTrajectoryRun();
    run.result.panels[0].tracks[0].layers[1].id = "other";

    expect(colorOf(layersOf(run.result)[1])).toBe("glucose-in-range");
  });
});
