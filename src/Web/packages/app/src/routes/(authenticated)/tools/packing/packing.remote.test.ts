import { beforeEach, describe, expect, it, vi } from "vitest";
import { answerUnauthorizedQuery } from "#lib/server/unauthorized-query.js";

const getDailySummary = vi.fn();
const getAll = vi.fn();
let isAuthenticated: boolean;

vi.mock("$app/server", () => ({
  getRequestEvent: () => ({
    locals: {
      isAuthenticated,
      isShareHost: false,
      signInAddress: () => "/auth/login?returnUrl=%2Ftools%2Fpacking",
      answerUnauthorizedQuery(): never {
        return answerUnauthorizedQuery(this);
      },
      apiClient: { dataOverview: { getDailySummary }, deviceEvent: { getAll } },
    },
  }),
  query: (fn: unknown) => fn,
}));

const { getPackingHints } = await import("./packing.remote");

describe("getPackingHints", () => {
  beforeEach(() => {
    getDailySummary.mockReset().mockResolvedValue({ days: [] });
    getAll.mockReset().mockResolvedValue({ data: [] });
  });

  it("sends a signed-out caller to sign in, returning to the page, without asking the API", async () => {
    isAuthenticated = false;

    await expect(getPackingHints()).rejects.toMatchObject({
      status: 302,
      location: "/auth/login?returnUrl=%2Ftools%2Fpacking",
    });
    expect(getDailySummary).not.toHaveBeenCalled();
  });

  it("reads the hints for a signed-in caller", async () => {
    isAuthenticated = true;

    await expect(getPackingHints()).resolves.toMatchObject({
      avgTdd: null,
      eventIntervals: {},
    });
  });
});
