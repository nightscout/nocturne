import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const getSummary = vi.fn();
const unauthorized = vi.fn(() => {
  throw new Error("signed out");
});

vi.mock("$app/server", () => ({
  getRequestEvent: () => ({
    locals: { answerUnauthorizedCommand: unauthorized, apiClient: { summary: { getSummary } } },
  }),
  command: (fn: unknown) => fn,
}));

const { readSummary } = await import("./summary-read.remote");

describe("readSummary", () => {
  beforeEach(() => {
    getSummary.mockReset();
    vi.spyOn(console, "error").mockImplementation(() => {});
  });
  afterEach(() => vi.restoreAllMocks());

  it("gives the server's answer", async () => {
    getSummary.mockResolvedValue({ serverMills: 1 });

    expect(await readSummary()).toEqual({ serverMills: 1 });
  });

  it("answers a caller who is not signed in as every command does", async () => {
    getSummary.mockRejectedValue({ status: 401 });

    await expect(readSummary()).rejects.toThrow("signed out");
  });

  it.each([
    [403, 403],
    [429, 429],
    [502, 500],
    [undefined, 500],
  ])("answers the API's %s with %d", async (status, expected) => {
    getSummary.mockRejectedValue({ status });

    await expect(readSummary()).rejects.toMatchObject({ status: expected });
  });
});
