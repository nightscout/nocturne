import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { goalTrajectorySpec } from "#lib/components/goals/goal-trajectory-spec.js";

const { runCustomReport } = vi.hoisted(() => ({
  runCustomReport: vi.fn(async (_request: { spec: unknown }) => ({ result: { panels: [] }, errors: [] })),
}));

// As SvelteKit runs a query: the input goes through the schema before the handler sees it.
vi.mock("$app/server", () => ({
  query:
    (schema: { parse: (input: unknown) => unknown }, handler: (input: unknown) => unknown) =>
    async (input: unknown) =>
      handler(schema.parse(input)),
  getRequestEvent: () => ({ locals: { apiClient: { customReports: { runCustomReport } } } }),
}));

const { getGoalTrajectory } = await import("./goal-trajectory.remote");

const NOW = Date.UTC(2026, 10, 29, 12);
const request = {
  goalId: "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa",
  dataset: "glucose_statistics",
  field: "cv",
  days: 30,
  since: NOW - 40 * 86_400_000,
  dueOn: "2027-03-01",
};

describe("getGoalTrajectory", () => {
  beforeEach(() => {
    vi.useFakeTimers();
    vi.setSystemTime(NOW);
    runCustomReport.mockClear();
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

  it("takes a goal with no due date", async () => {
    const { dueOn: _, ...open } = request;

    await expect(getGoalTrajectory(open)).resolves.toBeDefined();
  });

  it.each([
    ["a goal id that is not a UUID", { goalId: "1 OR 1=1" }],
    ["more days than a goal covers", { days: 91 }],
    ["no days", { days: 0 }],
    ["a part of a day", { days: 1.5 }],
    ["a dataset name longer than the API takes", { dataset: "x".repeat(65) }],
    ["an empty field", { field: "" }],
    ["a start before 1970", { since: -1 }],
    ["a due date with a time", { dueOn: "2027-03-01T00:00:00Z" }],
    ["a due date that is no date", { dueOn: "2027-02-30" }],
  ])("refuses %s, and runs nothing", async (_, wrong) => {
    await expect(getGoalTrajectory({ ...request, ...wrong })).rejects.toThrow();
    expect(runCustomReport).not.toHaveBeenCalled();
  });

  it.each([401, 403, 429])("answers the API's %i with the same status", async (status) => {
    runCustomReport.mockRejectedValueOnce({ status });

    await expect(getGoalTrajectory(request)).rejects.toMatchObject({ status });
  });

  it("answers any other failure with 500, and logs it", async () => {
    const log = vi.spyOn(console, "error").mockImplementation(() => {});
    runCustomReport.mockRejectedValueOnce(new Error("socket closed"));

    await expect(getGoalTrajectory(request)).rejects.toMatchObject({ status: 500 });
    expect(log).toHaveBeenCalled();
  });
});
