import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { LegacyConsumableKind, TimeZoneUnavailableReason } from "#lib/api/index.js";
import { signInLocals } from "#lib/test-utils/sign-in-locals.js";

const getDailyBasalBolusRatios = vi.fn();
const getRenewalIntervals = vi.fn();
let isAuthenticated: boolean;

vi.mock("$app/server", () => ({
  getRequestEvent: () => ({
    locals: {
      ...signInLocals(false, "/tools/packing"),
      isAuthenticated,
      apiClient: {
        patientTimezone: { getPatientTimezone: async () => ({ timezone: "Pacific/Auckland" }) },
        statistics: { getDailyBasalBolusRatios },
        deviceEvent: { getRenewalIntervals },
      },
    },
  }),
  query: (schemaOrFn: unknown, fn?: unknown) => fn ?? schemaOrFn,
}));

const { getPackingHints } = await import("./packing.remote");

describe("getPackingHints", () => {
  beforeEach(() => {
    isAuthenticated = true;
    getDailyBasalBolusRatios.mockReset().mockResolvedValue({ completeDays: 0 });
    getRenewalIntervals.mockReset().mockResolvedValue([]);
  });

  afterEach(() => {
    vi.useRealTimers();
    vi.restoreAllMocks();
  });

  it("sends a signed-out caller to sign in, returning to the page, without asking the API", async () => {
    isAuthenticated = false;

    await expect(getPackingHints()).rejects.toMatchObject({
      status: 302,
      location: "/auth/login?returnUrl=%2Ftools%2Fpacking",
    });
    expect(getDailyBasalBolusRatios).not.toHaveBeenCalled();
  });

  it("asks for the patient's 14 days before today and the day on each side of them, across a new year", async () => {
    vi.useFakeTimers({ toFake: ["Date"], now: new Date("2026-01-05T12:00:00.000Z") });

    await getPackingHints();

    expect(getDailyBasalBolusRatios.mock.calls[0].slice(0, 2)).toEqual([
      "2025-12-21T11:00:00.000Z",
      "2026-01-06T10:59:59.999Z",
    ]);
  });

  it("gives the server's average over complete days, not one over the days it lists", async () => {
    getDailyBasalBolusRatios.mockResolvedValue({
      dailyData: [{ total: 40 }, { total: 5 }],
      averageTdd: 22.5,
      completeDayAverageTdd: 40,
      completeDays: 1,
    });

    await expect(getPackingHints()).resolves.toMatchObject({
      avgTdd: 40,
      completeDays: 1,
      doseHistoryFailed: false,
    });
  });

  it("gives no average when no day is complete", async () => {
    getDailyBasalBolusRatios.mockResolvedValue({ averageTdd: 5, completeDays: 0 });

    await expect(getPackingHints()).resolves.toEqual({
      avgTdd: null,
      completeDays: 0,
      doseHistoryFailed: false,
      timeZoneUnavailableReason: null,
      renewalIntervals: [],
    });
  });

  it("passes on why the server has no local days to average", async () => {
    getDailyBasalBolusRatios.mockResolvedValue({
      completeDays: 0,
      timeZoneUnavailableReason: TimeZoneUnavailableReason.NotConfigured,
    });

    await expect(getPackingHints()).resolves.toMatchObject({
      avgTdd: null,
      doseHistoryFailed: false,
      timeZoneUnavailableReason: TimeZoneUnavailableReason.NotConfigured,
    });
  });

  it("says so when the dose history cannot be read", async () => {
    vi.spyOn(console, "error").mockImplementation(() => {});
    getDailyBasalBolusRatios.mockRejectedValue(new Error("down"));

    await expect(getPackingHints()).resolves.toMatchObject({
      avgTdd: null,
      doseHistoryFailed: true,
    });
  });

  it("passes on the server's change intervals of the last 90 days as they are", async () => {
    vi.useFakeTimers({ toFake: ["Date"], now: new Date("2026-07-05T12:00:00.000Z") });
    const intervals = [
      { renewal: LegacyConsumableKind.Site, averageDays: 2.8437, intervalCount: 31 },
      { renewal: LegacyConsumableKind.Sensor, averageDays: undefined, intervalCount: 0 },
    ];
    getRenewalIntervals.mockResolvedValue(intervals);

    await expect(getPackingHints()).resolves.toMatchObject({ renewalIntervals: intervals });
    const [from, to] = getRenewalIntervals.mock.calls[0];
    expect(to).toBe("2026-07-05T12:00:00.000Z");
    expect(Math.round((Date.parse(to) - Date.parse(from)) / 86_400_000)).toBe(90);
  });

  it("gives no change intervals when they cannot be read, and still the dose average", async () => {
    vi.spyOn(console, "error").mockImplementation(() => {});
    getDailyBasalBolusRatios.mockResolvedValue({ completeDayAverageTdd: 40, completeDays: 1 });
    getRenewalIntervals.mockRejectedValue(new Error("down"));

    await expect(getPackingHints()).resolves.toMatchObject({ avgTdd: 40, renewalIntervals: [] });
  });
});
