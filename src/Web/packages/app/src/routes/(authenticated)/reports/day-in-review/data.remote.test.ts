import { describe, expect, it, vi } from "vitest";

const aps = vi.hoisted(() => ({ read: vi.fn<() => Promise<{ data: { id: string }[] }>>() }));

vi.mock("$app/server", () => ({
  getRequestEvent: () => ({
    locals: {
      apiClient: {
        sensorGlucose: { getAll: () => Promise.resolve({ data: [] }) },
        bolus: { getAll: () => Promise.resolve({ data: [{ id: "bolus-1" }] }) },
        carbIntake: { getAll: () => Promise.resolve({ data: [] }) },
        note: { getAll: () => Promise.resolve({ data: [] }) },
        statistics: { calculateTreatmentSummary: () => Promise.resolve({ bolusCount: 1 }) },
      },
    },
  }),
  query: (_schema: unknown, fn: unknown) => fn,
}));
vi.mock("#lib/api/report-range.js", () => ({
  getPatientTimeZone: () => Promise.resolve("UTC"),
}));
vi.mock("#lib/api/generated/apsSnapshots.generated.remote.js", () => ({ getAll: aps.read }));
vi.mock("#lib/api/generated/statistics.generated.remote.js", () => ({
  getInsulinDeliveryStatistics: () => Promise.resolve({ tdd: 20 }),
}));

const { getDayInReviewData } = await import("./data.remote");
const failing = (status: number) => Promise.reject(Object.assign(new Error("no"), { status }));

describe("Day in review data", () => {
  it("serves the day without its loop cycles to a viewer who may not read devices", async () => {
    aps.read.mockImplementation(() => failing(403));

    const day = await getDayInReviewData("2026-01-05");

    expect(day.apsSnapshots).toEqual([]);
    expect(day.boluses).toHaveLength(1);
  });

  it("fails when the loop cycles could not be read for another reason", async () => {
    aps.read.mockImplementation(() => failing(500));

    await expect(getDayInReviewData("2026-01-05")).rejects.toThrow("no");
  });
});
