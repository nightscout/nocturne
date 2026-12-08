import { describe, it, expect, vi } from "vitest";
import {
  DiabetesPopulation,
  TimeZoneUnavailableReason,
} from "#lib/api/index.js";

const getRangeAnalytics = vi.fn(async (..._args: unknown[]) => ({
  analysis: {},
  averagedStats: [],
  hourlyBandThresholds: {},
  contributingDevices: [],
  timeZoneUnavailableReason: TimeZoneUnavailableReason.NotConfigured,
}));

vi.mock("$app/server", () => ({
  getRequestEvent: () => ({
    locals: {
      isShareHost: false,
      apiClient: {
        statistics: {
          getRangeAnalytics,
          getInsulinDeliveryStatistics: async () => ({}),
          getAidSystemMetrics: async () => ({}),
          getHourlyInsulinDelivery: async () => ({ hours: [] }),
        },
        sensorGlucose: { getAll: async () => ({ data: [], pagination: { total: 0 } }) },
        profile: { getActiveSchedules: async () => [] },
      },
    },
    url: new URL("https://app.example.test/reports"),
  }),
  query: (schemaOrFn: unknown, fn?: unknown) => fn ?? schemaOrFn,
}));

vi.mock("#lib/server/patient-timezone.js", () => ({
  resolvePatientTimeZone: async () => "UTC",
  readable: async (read: () => Promise<unknown>) => read(),
}));

vi.mock("./glucose-pagination", () => ({ fetchAllGlucose: async () => [] }));

const { getAgpAnalysis, getReportsAnalysis } = await import("./reports.remote");
const { getIdpData } = await import("./idp.remote");

const range = { from: "2026-03-01", to: "2026-03-14" };

describe("range analytics time zone reason", () => {
  it.each([
    ["getReportsAnalysis", () => getReportsAnalysis(range)],
    ["getIdpData", () => getIdpData(range)],
  ])("%s forwards the reason the API carries", async (_name, call) => {
    const result = (await call()) as { timeZoneUnavailableReason?: TimeZoneUnavailableReason };

    expect(result.timeZoneUnavailableReason).toBe(TimeZoneUnavailableReason.NotConfigured);
  });
});

describe("the population a report is judged against", () => {
  it("is left to the server, which uses the person's target group", async () => {
    getRangeAnalytics.mockClear();

    await getReportsAnalysis(range);

    expect(getRangeAnalytics.mock.calls[0]?.[2]).toBeUndefined();
  });

  it("is the standard's fixed consensus ranges for the AGP report", async () => {
    getRangeAnalytics.mockClear();

    await getAgpAnalysis(range);

    expect(getRangeAnalytics.mock.calls[0]?.[2]).toBe(
      DiabetesPopulation.Type1Adult
    );
  });
});
