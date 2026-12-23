import { describe, expect, it, vi } from "vitest";
import { load } from "./+page.server";

type LoadEvent = Parameters<typeof load>[0];

function runLoad(viewer: object, isDataRequest = false) {
  const getAvailableYears = vi.fn(async () => ({ years: [2025] }));
  const getYearSummary = vi.fn(async (_year: number): Promise<object> => ({ dailySummary: {} }));
  const run = () =>
    load({
      locals: { apiClient: { dataOverview: { getAvailableYears, getYearSummary } }, ...viewer },
      isDataRequest,
    } as unknown as LoadEvent) as {
      opening: { year: number; years: Promise<unknown>; summary: Promise<unknown> } | null;
    };
  return { run, getAvailableYears, getYearSummary };
}

describe("year overview page load", () => {
  it("does not wait for the reads it starts", () => {
    const { run, getYearSummary } = runLoad({ isAuthenticated: true });
    getYearSummary.mockReturnValue(new Promise(() => {}));

    const { opening } = run();

    expect(opening?.summary).toBeInstanceOf(Promise);
    expect(getYearSummary).toHaveBeenCalledExactlyOnceWith(opening?.year);
  });

  it("answers null for a read that fails", async () => {
    const { run, getYearSummary } = runLoad({ isShareHost: true });
    getYearSummary.mockRejectedValue(new Error("down"));

    const { opening } = run();

    await expect(opening?.summary).resolves.toBeNull();
    await expect(opening?.years).resolves.toEqual({ years: [2025] });
  });

  it.each([
    ["a viewer who is not signed in", {}, false],
    ["a client navigation", { isAuthenticated: true }, true],
  ])("starts nothing for %s", (_, viewer, isDataRequest) => {
    const { run, getAvailableYears, getYearSummary } = runLoad(viewer, isDataRequest);

    expect(run().opening).toBeNull();
    expect(getAvailableYears).not.toHaveBeenCalled();
    expect(getYearSummary).not.toHaveBeenCalled();
  });
});
