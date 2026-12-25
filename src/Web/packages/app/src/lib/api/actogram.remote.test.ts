import { describe, expect, it, vi } from "vitest";

const { getActogram } = vi.hoisted(() => ({
  getActogram: vi.fn(
    async (_input: Record<string, unknown>): Promise<Record<string, unknown>> => ({})
  ),
}));

vi.mock("$app/server", () => ({
  query: (_schema: unknown, fn: unknown) => fn,
}));
vi.mock("#lib/api/generated/actograms.generated.remote.js", () => ({ getActogram }));

const { getActogramData } = await import("./actogram.remote");

describe("getActogramData", () => {
  it("passes the data's own glucose maximum on", async () => {
    getActogram.mockResolvedValueOnce({ glucoseMax: 412 });

    expect(await getActogramData({ from: 0, to: 1 })).toMatchObject({ glucoseMax: 412 });
  });

  it("keeps the mark of a reading that readings are missing before", async () => {
    getActogram.mockResolvedValueOnce({ glucose: [{ time: 1, sgv: 100, startsRun: true }] });

    expect((await getActogramData({ from: 0, to: 1 })).glucoseData).toEqual([
      expect.objectContaining({ mills: 1, startsRun: true }),
    ]);
  });

  it("keeps the side of the sensor's range that a reading was past", async () => {
    getActogram.mockResolvedValueOnce({
      glucose: [{ time: 1, sgv: 39, outsideSensorRange: "Below" }],
    });

    expect((await getActogramData({ from: 0, to: 1 })).glucoseData).toEqual([
      expect.objectContaining({ mills: 1, outsideSensorRange: "Below" }),
    ]);
  });

  it("passes on the days whose steps came as one total", async () => {
    getActogram.mockResolvedValueOnce({ daysWithUntimedSteps: ["2025-01-10"] });

    expect((await getActogramData({ from: 0, to: 1 })).daysWithUntimedSteps).toEqual([
      "2025-01-10",
    ]);
  });

  it("carries null, not undefined, when there are no readings", async () => {
    getActogram.mockResolvedValueOnce({});

    expect((await getActogramData({ from: 0, to: 1 })).glucoseMax).toBeNull();
  });
});
