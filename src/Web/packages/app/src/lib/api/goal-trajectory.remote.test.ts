import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { goalTrajectorySpec } from "#lib/components/goals/goal-trajectory-spec.js";
import { signedOutLocals } from "#lib/test-utils/signed-out-locals.js";

const { runCustomReport } = vi.hoisted(() => ({
  runCustomReport: vi.fn(async (_request: { spec: unknown }) => ({ result: { panels: [] }, errors: [] })),
}));

let isShareHost = false;

// As SvelteKit runs a query: the input goes through the schema before the handler sees it.
vi.mock("$app/server", () => ({
  query:
    (schema: { parse: (input: unknown) => unknown }, handler: (input: unknown) => unknown) =>
    async (input: unknown) =>
      handler(schema.parse(input)),
  getRequestEvent: () => ({
    locals: {
      ...signedOutLocals(isShareHost, "/goals"),
      apiClient: { customReports: { runCustomReport } },
    },
  }),
}));

const { getGoalTrajectory } = await import("./goal-trajectory.remote");

const NOW = Date.UTC(2026, 10, 29, 12);
const request = {
  goalId: "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa",
  dataset: "glucose_statistics",
  field: "cv",
  days: 30,
  since: NOW - 40 * 86_400_000,
};

describe("getGoalTrajectory", () => {
  beforeEach(() => {
    vi.useFakeTimers();
    vi.setSystemTime(NOW);
    runCustomReport.mockClear();
    isShareHost = false;
  });
  afterEach(() => {
    vi.useRealTimers();
    vi.restoreAllMocks();
  });

  it("runs the goal's trajectory spec, to now, under the reader's own client", async () => {
    const run = await getGoalTrajectory(request);

    expect(run).toEqual({ result: { panels: [] }, errors: [] });
    const { spec } = runCustomReport.mock.calls[0][0] as { spec: ReturnType<typeof goalTrajectorySpec> };
    expect(spec.range.to).toBe(new Date(NOW).toISOString());
    expect(spec.panels[0].tracks[0].layers.map((l) => l.dataset.name)).toEqual(["rolling_figures", "goals"]);
    expect(spec.panels[0].tracks[0].layers[0].dataset).toMatchObject({ windowDays: 30 });
  });

  it.each([
    ["a goal id that is not a UUID", { goalId: "1 OR 1=1" }],
    ["more days than a goal covers", { days: 91 }],
    ["no days", { days: 0 }],
    ["a part of a day", { days: 1.5 }],
    ["a dataset name longer than the API takes", { dataset: "x".repeat(65) }],
    ["an empty field", { field: "" }],
    ["a start before 1970", { since: -1 }],
    ["a start that is no number", { since: "2026-11-01" }],
  ])("refuses %s, and runs nothing", async (_, wrong) => {
    await expect(getGoalTrajectory({ ...request, ...wrong } as typeof request)).rejects.toThrow();
    expect(runCustomReport).not.toHaveBeenCalled();
  });

  it.each([403, 429])(
    "answers the API's %i with the same status",
    async (status) => {
      runCustomReport.mockRejectedValueOnce({ status });

      await expect(getGoalTrajectory(request)).rejects.toMatchObject({
        status,
      });
    }
  );

  it("sends an expired session to sign in, returning to the page", async () => {
    runCustomReport.mockRejectedValueOnce({ status: 401 });

    await expect(getGoalTrajectory(request)).rejects.toMatchObject({
      status: 302,
      location: "/auth/login?returnUrl=%2Fgoals",
    });
  });

  it("fails on a share host rather than sending the viewer to sign in", async () => {
    isShareHost = true;
    runCustomReport.mockRejectedValueOnce({ status: 401 });

    const rejection = await getGoalTrajectory(request).catch(
      (thrown: unknown) => thrown
    );

    expect(rejection).toMatchObject({ status: 401 });
    expect(rejection).not.toHaveProperty("location");
  });

  it("answers any other failure with 500, and logs it", async () => {
    const log = vi.spyOn(console, "error").mockImplementation(() => {});
    runCustomReport.mockRejectedValueOnce(new Error("socket closed"));

    await expect(getGoalTrajectory(request)).rejects.toMatchObject({ status: 500 });
    expect(log).toHaveBeenCalled();
  });
});
