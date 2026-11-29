import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const { runCustomReport } = vi.hoisted(() => ({
  runCustomReport: vi.fn(async (_request: { spec: unknown }) => ({ result: { panels: [] }, errors: [] })),
}));

vi.mock("$app/server", () => ({
  query: (_schema: unknown, fn: unknown) => fn,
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
    const { spec } = runCustomReport.mock.calls[0][0] as { spec: ReturnType<typeof import("#lib/components/goals/goal-trajectory-spec.js").goalTrajectorySpec> };
    expect(spec.range.to).toBe(new Date(NOW).toISOString());
    expect(spec.panels[0].tracks[0].layers.map((l) => l.dataset.name)).toEqual(["rolling_figures", "goals"]);
    expect(spec.panels[0].tracks[0].layers[0].dataset).toMatchObject({ windowDays: 30 });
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
