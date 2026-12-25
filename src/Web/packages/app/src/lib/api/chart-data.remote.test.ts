import { describe, expect, it, vi } from "vitest";

const { getDashboardChartData } = vi.hoisted(() => ({
  getDashboardChartData: vi.fn(async (_input: Record<string, unknown>) => ({})),
}));

vi.mock("$app/server", () => ({
  query: (_schema: unknown, fn: unknown) => fn,
}));
vi.mock("#lib/api/generated/chartDatas.generated.remote.js", () => ({ getDashboardChartData }));

const { getChartData } = await import("./chart-data.remote");

describe("getChartData", () => {
  it("never asks for the heart-rate and step series the chart does not draw", async () => {
    await getChartData({ startTime: 0, endTime: 1, intervalMinutes: 5 });

    expect(getDashboardChartData).toHaveBeenCalledWith(
      expect.objectContaining({ includeHealthSeries: false })
    );
  });

  it("stamps the answer with the time the read began", async () => {
    vi.useFakeTimers({ now: 1000 });
    getDashboardChartData.mockImplementationOnce(async () => {
      vi.setSystemTime(5000);
      return {};
    });

    const { readAt } = await getChartData({ startTime: 0, endTime: 1, intervalMinutes: 5 });

    expect(readAt).toBe(1000);
    vi.useRealTimers();
  });
});
