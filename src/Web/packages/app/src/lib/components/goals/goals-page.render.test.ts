import { describe, expect, it, vi } from "vitest";
import { render } from "svelte/server";
import { LayeredChart } from "@nocturne/charts";
import { readReport } from "@nocturne/charts/core";
import { makeGoal, makeGoals, makeTrajectoryRun } from "./goal-fixtures.js";

/** A query as the server has it: nothing in `current`, and its value for whoever awaits it. */
function serverQuery<T>(value: T) {
  return { current: undefined, error: undefined, then: (done: (value: T) => unknown) => Promise.resolve(value).then(done) };
}

vi.mock("#lib/api/generated/goals.generated.remote.js", () => ({
  getGoals: () => serverQuery(makeGoals([makeGoal({ dueOn: "2027-03-01" })])),
}));
vi.mock("#lib/api/goal-trajectory.remote.js", () => ({
  getGoalTrajectory: () => serverQuery(makeTrajectoryRun()),
}));

const { default: GoalsPage } = await import("./GoalsPage.svelte");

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

  // layerchart draws nothing on the server unless it is told to, which is why the page passes `ssr`.
  it("would hold no chart without the ssr prop", () => {
    const panel = readReport(makeTrajectoryRun().result)!.panels[0];
    const format = { locale: "en-GB", hour12: false, timeZone: "UTC" };

    expect(render(LayeredChart, { props: { panel, format } }).body).not.toContain("report-layer-step");
    expect(render(LayeredChart, { props: { panel, format, ssr: true } }).body).toContain("report-layer-step");
  });
});
