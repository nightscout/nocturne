import { beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "svelte/server";
import { LayeredChart } from "@nocturne/charts";
import { readReport } from "@nocturne/charts/core";
import { TODAY, makeGoal, makeGoals, makeTrajectoryRun } from "./goal-fixtures.js";

/** A query as the server has it: nothing in `current`, and its value, or its rejection, for whoever awaits it. */
function serverQuery<T>(read: () => Promise<T>) {
  return {
    current: undefined,
    error: undefined,
    then: (done: (value: T) => unknown, failed?: (reason: unknown) => unknown) => read().then(done, failed),
  };
}

const reads = vi.hoisted(() => ({
  goals: (): Promise<unknown> => Promise.resolve(undefined),
  trajectory: (): Promise<unknown> => Promise.resolve(undefined),
  today: (): Promise<unknown> => Promise.resolve(undefined),
}));

vi.mock("#lib/api/generated/goals.generated.remote.js", () => ({ getGoals: () => serverQuery(() => reads.goals()) }));
vi.mock("#lib/api/goal-trajectory.remote.js", () => ({ getGoalTrajectory: () => serverQuery(() => reads.trajectory()) }));
vi.mock("#lib/api/reports.remote.js", () => ({ getReportsToday: () => serverQuery(() => reads.today()) }));

const { default: GoalsPage } = await import("./GoalsPage.svelte");

/** What the kit's `error(status)` rejects a query with. */
const refused = (status: number) => Promise.reject({ status, body: { message: "Too many requests" } });

beforeEach(() => {
  reads.goals = async () => makeGoals([makeGoal({ dueOn: "2027-03-01" })]);
  reads.trajectory = async () => makeTrajectoryRun();
  reads.today = async () => TODAY;
});

describe("the Goals page in the server's render", () => {
  it("holds the strip, the record and the chart: the line, the steps, the reached mark, today and the due date", async () => {
    const { body } = await render(GoalsPage);

    expect(body).toContain('role="tablist"');
    expect(body.match(/data-testid="goal-cell"/g)).toHaveLength(1);
    expect(body).toContain('data-testid="goal-record"');
    expect(body).toContain('<svg width="720" height="240"');
    expect(body.match(/data-testid="report-layer-step"/g)).toHaveLength(2);
    expect(body).toContain('data-testid="report-layer-line"');
    expect(body).toContain('data-testid="report-layer-reached"');
    expect(body).toContain('data-testid="report-horizon"');
    expect(body).toContain('data-testid="report-horizon-now-label"');
    expect(body).toContain('data-testid="report-horizon-mark-label"');
    expect(body).not.toContain('data-slot="skeleton"');
  });

  it("shows the 720 px plot only on a viewport wide enough for it, and keeps its box's height on a narrower one", async () => {
    const { body } = await render(GoalsPage);

    const box = body.match(/<div class="([^"]*)"[^>]*data-testid="report-layered-chart"/)?.[1] ?? "";
    expect(box).toContain("max-xl:invisible");
    expect(box).toContain("overflow-hidden");
    expect(box).toContain("h-(--plot-height)");
    expect(body).toContain("data-server-size");
  });

  it("keeps the strip and the record, and says the chart could not be read, when the run fails", async () => {
    reads.trajectory = () => refused(429);

    const { body } = await render(GoalsPage);

    expect(body).toContain('role="tablist"');
    expect(body.match(/data-testid="goal-cell"/g)).toHaveLength(1);
    expect(body).toContain('data-testid="goal-record"');
    expect(body).toMatch(/data-testid="goal-trajectory"[^>]*>\s*(<!--[^>]*-->)*\s*<p class="text-sm" role="alert"/);
    expect(body).not.toContain("report-layered-chart");
    expect(body).not.toContain('data-testid="goals-error"');
  });

  it("shows the page's error state, with its heading, when the goals cannot be read", async () => {
    reads.goals = () => refused(500);

    const { body } = await render(GoalsPage);

    expect(body).toContain('data-testid="goals-error"');
    expect(body).toContain('role="alert"');
    expect(body).toContain("<h1");
    expect(body).not.toContain('role="tablist"');
    expect(body).not.toContain('data-testid="goals-empty"');
  });

  // The words are not asserted here: this suite runs the translation transform with no catalogue loaded.
  it("renders the goals when the person's date cannot be read", async () => {
    reads.today = () => refused(500);

    const { body } = await render(GoalsPage);

    expect(body).toContain('role="tablist"');
    expect(body).toContain('data-testid="report-layered-chart"');
    expect(body).not.toContain('data-testid="goals-error"');
  });

  // layerchart draws nothing on the server unless it is told to, which is why the page passes `ssr`.
  it("would hold no chart without the ssr prop", () => {
    const panel = readReport(makeTrajectoryRun().result)!.panels[0];
    const format = { locale: "en-GB", hour12: false, timeZone: "UTC" };

    expect(render(LayeredChart, { props: { panel, format } }).body).not.toContain("report-layer-step");
    expect(render(LayeredChart, { props: { panel, format, ssr: true } }).body).toContain("report-layer-step");
  });
});
