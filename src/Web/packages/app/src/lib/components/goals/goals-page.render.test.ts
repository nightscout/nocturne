import { beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "svelte/server";
import { redirect } from "@sveltejs/kit";
import { GoalUncheckableReason } from "@nocturne/api-client";
import { LayeredChart } from "@nocturne/charts";
import { readReport } from "@nocturne/charts/core";
import { makeGoal, makeGoals, makeTrajectoryRun } from "./goal-fixtures.js";

/**
 * A query as the server has it: nothing in `current`, and its value, or its rejection, for whoever
 * awaits it.
 */
function serverQuery<T>(read: () => Promise<T>) {
  return {
    current: undefined,
    error: undefined,
    then: (done: (value: T) => unknown, failed?: (reason: unknown) => unknown) =>
      read().then(done, failed),
  };
}

const reads = vi.hoisted(() => ({
  goals: (): Promise<unknown> => Promise.resolve(undefined),
  trajectory: (): Promise<unknown> => Promise.resolve(undefined),
  /** What the load did, in order: the layout's answer, each read. */
  order: [] as string[],
  /** Each request a trajectory was awaited for. */
  awaited: [] as unknown[],
}));

vi.mock("#lib/api/generated/goals.generated.remote.js", () => ({
  getGoals: () =>
    serverQuery(() => {
      reads.order.push("goals");
      return reads.goals();
    }),
}));
vi.mock("#lib/api/goal-trajectory.remote.js", () => ({
  getGoalTrajectory: (request: unknown) =>
    serverQuery(() => {
      reads.order.push("trajectory");
      reads.awaited.push(request);
      return reads.trajectory();
    }),
}));

const { default: GoalsPage } = await import("./GoalsPage.svelte");
const { load } = await import("../../../routes/(authenticated)/goals/+page.js");

/** The page as the server renders it: the route's load first, then the page with what the load read. */
const renderPage = async () => render(GoalsPage, { props: await load({ parent: layout }) });

/** The layout's loads, which answer a round trip after the page's load starts. */
const layout = async () => {
  await new Promise((resolve) => setTimeout(resolve, 5));
  reads.order.push("layout");
};

/** What the kit's `redirect` throws, as the generated client does on a 401. */
function redirectTo(location: string): unknown {
  try {
    redirect(302, location);
  } catch (thrown) {
    return thrown;
  }
}

/** What the kit's `error(status)` rejects a query with. */
const refused = (status: number) =>
  Promise.reject({ status, body: { message: "Too many requests" } });

beforeEach(() => {
  reads.goals = async () => makeGoals([makeGoal({ dueOn: "2027-03-01" })]);
  reads.trajectory = async () => makeTrajectoryRun();
  reads.awaited.length = 0;
  reads.order.length = 0;
});

describe("the Goals route's load", () => {
  it("reads nothing before the layout has answered", async () => {
    await load({ parent: layout });

    expect(reads.order).toEqual(["layout", "goals", "trajectory"]);
  });

  it("reads nothing where the layout sends the reader away", async () => {
    const away = { status: 302, location: "/auth/login" };

    await expect(load({ parent: () => Promise.reject(away) })).rejects.toBe(away);

    expect(reads.order).toEqual([]);
  });

  it("sends the reader on where a read answers with a redirect, and keeps any other refusal for the page", async () => {
    reads.goals = () => Promise.reject(redirectTo("/auth/login"));
    await expect(load({ parent: layout })).rejects.toMatchObject({
      status: 302,
      location: "/auth/login",
    });

    reads.goals = () => refused(500);
    const { first } = await load({ parent: layout });
    expect(first?.goals.error).toMatchObject({ status: 500 });
  });
});

describe("the Goals page in the server's render", () => {
  it("holds the strip, the record and the chart: the line, the steps, the reached mark, today and the due date", async () => {
    const { body } = await renderPage();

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
    expect(reads.awaited, "the page waits once, for the goal its render selects").toEqual([
      {
        goalId: "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa",
        dataset: "glucose_statistics",
        field: "timeInRangePercent",
        days: 14,
        since: Date.parse("2026-08-10T09:00:00Z"),
      },
    ]);
  });

  it("waits for no chart for a goal the reader cannot check, and none where no goal is in force", async () => {
    reads.goals = async () =>
      makeGoals([
        makeGoal({ progress: undefined, uncheckable: GoalUncheckableReason.HistoryLimited }),
      ]);
    const unchecked = await renderPage();
    reads.goals = async () => makeGoals([]);
    const empty = await renderPage();

    expect(unchecked.body).toContain('data-testid="goal-unchecked"');
    expect(empty.body).toContain('data-testid="goals-empty"');
    expect(reads.awaited).toEqual([]);
  });

  it("shows the 720 px plot only where the chart's own box is wide enough for it, and keeps the box's height where it is not", async () => {
    const { body } = await renderPage();

    const box =
      body.match(/<div class="([^"]*)"[^>]*data-testid="report-layered-chart"/)?.[1] ?? "";
    expect(box).toContain("@max-3xl:invisible");
    expect(box).not.toContain("max-xl:invisible");
    // With no JavaScript no later draw comes, so the narrower box shows this plot and scrolls.
    expect(box).toContain("noscript:@max-3xl:visible");
    expect(box).toContain("noscript:overflow-x-auto");
    expect(box).toContain("overflow-hidden");
    expect(box).toContain("h-(--plot-height)");
    expect(body).toContain("data-server-size");
    // The container the gate is measured against is the chart's own box, not the viewport.
    expect(body).toMatch(/<div class="@container" data-testid="report-layered-chart-box">/);
  });

  it("keeps the strip and the record, and says the chart could not be read, when the run fails", async () => {
    reads.trajectory = () => refused(429);

    const { body } = await renderPage();

    expect(body).toContain('role="tablist"');
    expect(body.match(/data-testid="goal-cell"/g)).toHaveLength(1);
    expect(body).toContain('data-testid="goal-record"');
    expect(body).toMatch(
      /data-testid="goal-trajectory"[^>]*>\s*(<!--[^>]*-->)*\s*<p class="text-sm" role="alert"/
    );
    expect(body).not.toContain("report-layered-chart");
    expect(body).not.toContain('data-testid="goals-error"');
  });

  it("shows the page's error state, with its heading, when the goals cannot be read", async () => {
    reads.goals = () => refused(500);

    const { body } = await renderPage();

    expect(body).toContain('data-testid="goals-error"');
    expect(body).toContain('role="alert"');
    expect(body).toContain("<h1");
    expect(body).not.toContain('role="tablist"');
    expect(body).not.toContain('data-testid="goals-empty"');
  });

  // layerchart draws nothing on the server unless it is told to, which is why the page passes `ssr`.
  it("would hold no chart without the ssr prop", () => {
    const panel = readReport(makeTrajectoryRun().result)!.panels[0];
    const format = { locale: "en-GB", hour12: false, timeZone: "UTC" };

    expect(render(LayeredChart, { props: { panel, format } }).body).not.toContain(
      "report-layer-step"
    );
    expect(render(LayeredChart, { props: { panel, format, ssr: true } }).body).toContain(
      "report-layer-step"
    );
  });
});
