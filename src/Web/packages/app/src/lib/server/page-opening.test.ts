import { describe, expect, it, vi } from "vitest";
import type { RouteId } from "$app/types";
import { startPageOpening } from "./page-opening";

const YEAR_OVERVIEW: RouteId = "/(authenticated)/reports/year-overview";

function start(viewer: object, routeId: RouteId = YEAR_OVERVIEW, isDataRequest = false) {
  const getAvailableYears = vi.fn(async () => ({ years: [2025] }));
  const getYearSummary = vi.fn(async (_year: number): Promise<object> => ({ dailySummary: {} }));
  const run = () =>
    startPageOpening(
      {
        apiClient: { dataOverview: { getAvailableYears, getYearSummary } },
        ...viewer,
      } as unknown as Parameters<typeof startPageOpening>[0],
      routeId,
      isDataRequest
    );
  return { run, getAvailableYears, getYearSummary };
}

describe("the reads a page opens with", () => {
  it("are started without waiting for them", () => {
    const { run, getYearSummary } = start({ isAuthenticated: true });
    getYearSummary.mockReturnValue(new Promise(() => {}));

    const opening = run();

    expect(opening?.summary).toBeInstanceOf(Promise);
    expect(getYearSummary).toHaveBeenCalledExactlyOnceWith(opening?.year);
  });

  it("are null where one fails", async () => {
    const { run, getYearSummary } = start({ isShareHost: true });
    getYearSummary.mockRejectedValue(new Error("down"));

    const opening = run();

    await expect(opening?.summary).resolves.toBeNull();
    await expect(opening?.years).resolves.toEqual({ years: [2025] });
  });

  it.each<[string, object, RouteId, boolean]>([
    ["a viewer who is not signed in", {}, YEAR_OVERVIEW, false],
    ["a data request", { isAuthenticated: true }, YEAR_OVERVIEW, true],
    ["another page", { isAuthenticated: true }, "/(authenticated)/reports/agp", false],
  ])("are not started for %s", (_, viewer, routeId, isDataRequest) => {
    const { run, getAvailableYears, getYearSummary } = start(viewer, routeId, isDataRequest);

    expect(run()).toBeNull();
    expect(getAvailableYears).not.toHaveBeenCalled();
    expect(getYearSummary).not.toHaveBeenCalled();
  });
});
