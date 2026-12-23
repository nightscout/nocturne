import { beforeEach, describe, expect, it, vi } from "vitest";
import type { RouteId } from "$app/types";
import { DOCUMENT_LIMIT_MS } from "#lib/server/document-limit.js";
import { openingKey } from "#lib/reports/opening.js";

const reads = vi.hoisted(() => {
  const query = (name: string) =>
    vi.fn((_arg?: unknown): Promise<unknown> => Promise.resolve({ from: name }));
  const named = (...names: string[]) =>
    Object.fromEntries(names.map((name) => [name, query(name)])) as Record<
      string,
      ReturnType<typeof query>
    >;
  return {
    overviews: named("getAvailableYears", "getYearSummary"),
    statistics: named("getHourlyPatterns", "getRangeAnalytics", "getWeekdayAverages"),
    actogram: named("getActogramRange"),
    battery: named("getBatteryReportData"),
    loop: named(
      "getDailyProfile",
      "getEnvelope",
      "getEventResponse",
      "getLoopHealth",
      "getPredictionAccuracy",
      "getRecurringEvents",
      "getSettingsEvidence"
    ),
    treatments: named("getTreatmentsData"),
    reports: named(
      "getBasalAnalysisReport",
      "getDailyBasalBolusReport",
      "getDataQualityReport",
      "getHourlyDeliveryReport",
      "getInsulinDeliveryReport",
      "getReadingCount",
      "getReportDays",
      "getReportRange",
      "getSiteChangeImpactReport",
      "getSleepTrends"
    ),
    timeZone: vi.fn(async (): Promise<string | null> => "Pacific/Kiritimati"),
  };
});
vi.mock("#lib/api/generated/dataOverviews.generated.remote.js", () => reads.overviews);
vi.mock("#lib/api/generated/statistics.generated.remote.js", () => reads.statistics);
vi.mock("#lib/api/generated/loopAnalysis.generated.remote.js", () => reads.loop);
vi.mock("#lib/api/actogram.remote.js", () => reads.actogram);
vi.mock("#lib/api/battery.remote.js", () => reads.battery);
vi.mock("../../routes/(authenticated)/reports/treatments/data.remote.js", () => reads.treatments);
vi.mock("#lib/api/reports.remote.js", () => reads.reports);
vi.mock("#lib/api/report-range.js", () => ({ getPatientTimeZone: reads.timeZone }));

const { startPageOpening } = await import("./page-opening");

const WINDOW = { startDate: "2026-02-01T00:00:00.000Z", endDate: "2026-02-14T23:59:59.999Z" };
const YEAR_OVERVIEW: RouteId = "/(authenticated)/reports/year-overview";
const EXECUTIVE_SUMMARY: RouteId = "/(authenticated)/reports/executive-summary";
const INSULIN_DELIVERY: RouteId = "/(authenticated)/reports/insulin-delivery";

const open = (
  routeId: RouteId,
  search = "",
  { isDataRequest = false, viewer = { isAuthenticated: true, isShareHost: false } } = {}
) => startPageOpening(viewer, routeId, new URLSearchParams(search), isDataRequest);

beforeEach(() => {
  vi.useFakeTimers({ toFake: ["Date"], now: Date.UTC(2026, 1, 14, 12) });
  vi.clearAllMocks();
  reads.reports.getReportRange.mockResolvedValue({ ...WINDOW, reachesToday: true });
  return () => vi.useRealTimers();
});

describe("the reads a page opens with", () => {
  it("are started without waiting for their answers", async () => {
    reads.overviews.getYearSummary.mockReturnValue(new Promise(() => {}));

    const opening = await open(YEAR_OVERVIEW);

    expect(opening?.answers[openingKey("getYearSummary", { year: 2026 })]).toBeInstanceOf(Promise);
  });

  it("cover the instants of the range where a report asks over them", async () => {
    const opening = await open(EXECUTIVE_SUMMARY, "days=14&from=2026-02-01&to=2026-02-14");

    const input = { days: 14, from: "2026-02-01", to: "2026-02-14" };
    expect(Object.keys(opening?.answers ?? {}).sort()).toEqual(
      [
        openingKey("getRangeAnalytics", WINDOW),
        openingKey("getReadingCount", input),
        openingKey("getReportRange", input),
      ].sort()
    );
  });

  const SEVEN_DAYS = { from: "2026-02-09", to: "2026-02-15" };
  const FORTNIGHT = { from: "2026-02-02", to: "2026-02-15" };
  const LOOP = { startDate: FORTNIGHT.from, endDate: FORTNIGHT.to };
  it.each([
    [
      "sleep",
      "?source=Oura",
      { getActogramRange: FORTNIGHT, getSleepTrends: { days: 14, ...FORTNIGHT, source: "Oura" } },
    ],
    ["steps", "", { getActogramRange: FORTNIGHT }],
    ["heart-rate", "", { getActogramRange: FORTNIGHT }],
    ["treatments", "", { getTreatmentsData: { days: 7, ...SEVEN_DAYS } }],
    ["battery", "", { getBatteryReportData: { ...SEVEN_DAYS, cycleLimit: 50 } }],
    ["data-quality/sensor-integrity", "", { getDataQualityReport: { days: 14, ...FORTNIGHT } }],
    [
      "loop-analysis/recurring-events",
      "?profile=Weekend&excludeIllness=false",
      {
        getEnvelope: { ...LOOP, profileName: "Weekend", excludeIllness: false },
        getRecurringEvents: { ...LOOP, profileName: "Weekend", excludeIllness: false },
      },
    ],
  ] satisfies [string, string, Record<string, object>][])(
    "are the ones %s asks for",
    async (report, search, asked) => {
       
      const opening = await open(`/(authenticated)/reports/${report}` as RouteId, search);

      expect(Object.keys(opening?.answers ?? {}).sort()).toEqual(
        Object.entries(asked)
          .map(([name, arg]) => openingKey(name, arg))
          .sort()
      );
    }
  );

  // It is already the 15th for the patient, and the report's own default is 30 days.
  it.each([
    ["the report's default without a range", ""],
    ["the report's default over another report's", "days=14&from=2026-02-02&to=2026-02-15"],
  ])("cover %s", async (_, search) => {
    await open(INSULIN_DELIVERY, search);

    expect(reads.reports.getInsulinDeliveryReport).toHaveBeenCalledExactlyOnceWith({
      from: "2026-01-17",
      to: "2026-02-15",
    });
  });

  it.each([
    ["picked", "days=7&from=2026-01-01&to=2026-01-07&isDefault=false"],
    ["linked without a day count", "from=2026-01-01&to=2026-01-07"],
  ])("cover a range someone %s", async (_, search) => {
    await open(INSULIN_DELIVERY, search);

    expect(reads.reports.getInsulinDeliveryReport).toHaveBeenCalledExactlyOnceWith({
      from: "2026-01-01",
      to: "2026-01-07",
    });
  });

  it.each(["Infinity", "1e400", "1e15", "-5"])("do not follow a count of %s days", async (days) => {
    await open(INSULIN_DELIVERY, `isDefault=false&days=${days}`);

    expect(reads.reports.getInsulinDeliveryReport).toHaveBeenCalledOnce();
  });

  it("are left to the page when its range takes too long", async () => {
    reads.timeZone.mockReturnValueOnce(new Promise(() => {}));
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });

    const opening = open(EXECUTIVE_SUMMARY);
    await vi.advanceTimersByTimeAsync(DOCUMENT_LIMIT_MS);

    await expect(opening).resolves.toBeNull();
  });

  it("are null where one fails, and leave out what needed it", async () => {
    vi.spyOn(console, "error").mockImplementation(() => {});
    reads.reports.getReportRange.mockRejectedValue(new Error("down"));

    const opening = await open(EXECUTIVE_SUMMARY);

    const [range] = Object.entries(opening?.answers ?? {}).filter(([key]) =>
      key.startsWith("getReportRange")
    );
    await expect(range[1]).resolves.toBeNull();
    expect(reads.statistics.getRangeAnalytics).not.toHaveBeenCalled();
  });

  it.each([
    [
      "a viewer who is not signed in",
      YEAR_OVERVIEW,
      { viewer: { isAuthenticated: false, isShareHost: false } },
    ],
    ["a data request", YEAR_OVERVIEW, { isDataRequest: true }],
    ["a page that has none", "/(authenticated)/food", {}],
  ] satisfies [string, RouteId, object][])("are not started for %s", async (_, routeId, how) => {
    await expect(open(routeId, "", how)).resolves.toBeNull();
    expect(reads.overviews.getYearSummary).not.toHaveBeenCalled();
    expect(reads.timeZone).not.toHaveBeenCalled();
  });
});
