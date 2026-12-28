import { beforeEach, describe, expect, it, vi } from "vitest";
import type { RouteId } from "$app/types";
import { DOCUMENT_LIMIT_MS } from "#lib/server/document-limit.js";
import { openingKey } from "#lib/reports/opening.js";
import { DayOfWeek, LoopAnalysisComparison } from "#lib/api/index.js";
import {
  eventResponseQuery,
  readEventResponse,
} from "#lib/components/reports/loop-analysis/event-response-filter.js";

const reads = vi.hoisted(() => {
  const query = (name: string) =>
    vi.fn((_arg?: unknown): Promise<unknown> => Promise.resolve({ from: name }));
  const named = (...names: string[]) =>
    Object.fromEntries(names.map((name) => [name, query(name)])) as Record<
      string,
      ReturnType<typeof query>
    >;
  return {
    overviews: named("getAvailableYears", "getEHbA1cTimeline", "getYearSummary"),
    glucose: named("getAll"),
    labs: named("getAll"),
    lows: named("getSuggestions"),
    uploads: named("getRejectedUploads"),
    nights: named("getSingleNightByDate"),
    day: named("getDayInReviewData"),
    profiles: named("getActiveSchedules"),
    statistics: named(
      "getAidSystemMetrics",
      "getHourlyInsulinDelivery",
      "getHourlyPatterns",
      "getInsulinDeliveryStatistics",
      "getRangeAnalytics",
      "getTimeInRangeTrend",
      "getWeekdayAverages"
    ),
    chart: named("getChartData"),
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
      "getErroneousReadingsReport",
      "getGlucoseGapsReport",
      "getHourlyDeliveryReport",
      "getInsulinDeliveryReport",
      "getReadingCount",
      "getReportDays",
      "getReportRange",
      "getReportsToday",
      "getSiteChangeImpactReport",
      "getSleepTrends"
    ),
    timeZone: vi.fn(async (): Promise<string | null> => "Pacific/Kiritimati"),
  };
});
vi.mock("#lib/api/generated/dataOverviews.generated.remote.js", () => reads.overviews);
vi.mock("#lib/api/generated/statistics.generated.remote.js", () => reads.statistics);
vi.mock("#lib/api/generated/loopAnalysis.generated.remote.js", () => reads.loop);
vi.mock("#lib/api/generated/profiles.generated.remote.js", () => reads.profiles);
vi.mock("#lib/api/generated/compressionLows.generated.remote.js", () => reads.lows);
vi.mock("#lib/api/generated/rejectedUploads.generated.remote.js", () => reads.uploads);
vi.mock("#lib/api/generated/sleepReports.generated.remote.js", () => reads.nights);
vi.mock("#routes/(authenticated)/reports/day-in-review/data.remote.js", () => reads.day);
vi.mock("#lib/api/generated/labHbA1cs.generated.remote.js", () => reads.labs);
vi.mock("#lib/api/generated/sensorGlucoses.generated.remote.js", () => reads.glucose);
vi.mock("#lib/api/actogram.remote.js", () => reads.actogram);
vi.mock("#lib/api/chart-data.remote.js", () => reads.chart);
vi.mock("#lib/api/battery.remote.js", () => reads.battery);
vi.mock("#routes/(authenticated)/reports/treatments/data.remote.js", () => reads.treatments);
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
  {
    isDataRequest = false,
    viewer = { isAuthenticated: true, isShareHost: false },
    params = {},
  } = {}
) => startPageOpening(viewer, routeId, new URLSearchParams(search), isDataRequest, params);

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

  it("come with a pulse that ends once all of them are answered", async () => {
    let answer!: (value: unknown) => void;
    reads.overviews.getYearSummary.mockReturnValue(new Promise((resolve) => (answer = resolve)));
    const ended = vi.fn();
    const opening = await open(YEAR_OVERVIEW);
    void opening?.pulse.next.then(ended);
    await opening?.answers[openingKey("getAvailableYears")];
    await new Promise((resolve) => setTimeout(resolve));
    expect(ended).not.toHaveBeenCalled();

    answer({});

    await vi.waitFor(() => expect(ended).toHaveBeenCalledExactlyOnceWith(null));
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
  const BETWEEN = { from: WINDOW.startDate, to: WINDOW.endDate };
  const COMPARED = {
    ...LOOP,
    compare: LoopAnalysisComparison.Custom,
    compareStartDate: "2026-01-01",
    compareEndDate: "2026-01-14",
    days: [DayOfWeek.Monday, DayOfWeek.Wednesday],
  };
  it.each<[string, string, Record<string, object>]>([
    ["sleep", "?source=Oura", { getSleepTrends: { days: 14, ...FORTNIGHT, source: "Oura" } }],
    [
      "idp",
      "",
      {
        getReportRange: { days: 14, ...FORTNIGHT, defaultDays: 14 },
        getSensorGlucose: { ...BETWEEN, limit: 1, offset: 0, includeTotal: true },
        getHourlyInsulinDelivery: WINDOW,
        getInsulinDeliveryStatistics: WINDOW,
        getActiveSchedules: BETWEEN,
        getRangeAnalytics: WINDOW,
        getAidSystemMetrics: WINDOW,
      },
    ],
    ["comparison", "", { getReportsToday: {} }],
    ["trends", "", { getTimeInRangeTrend: { period: "ThreeMonths", bucketSize: "Week" } }],
    [
      "trends",
      "?period=SixMonths&by=Month",
      { getTimeInRangeTrend: { period: "SixMonths", bucketSize: "Month" } },
    ],
    ["ehba1c", "", { getAvailableYears: {}, getLabResults: {}, getEHbA1cTimelines: {} }],
    ["data-quality", "", { getCompressionLowSuggestions: {}, getRejectedUploads: { limit: 1 } }],
    ["data-quality/compression-lows", "", { getCompressionLowSuggestions: {} }],
    ["data-quality/rejected-uploads", "", { getRejectedUploads: { limit: 25, offset: 0 } }],
    [
      "data-quality/erroneous-readings",
      "",
      { getErroneousReadingsReport: { days: 14, ...FORTNIGHT } },
    ],
    [
      "data-quality/cgm-comparison",
      "",
      { getReportRange: { days: 14, ...FORTNIGHT }, getRangeAnalytics: WINDOW },
    ],
    // It is already the 15th for the patient, whose days start at 10:00 UTC the day before.
    ...[
      ["", "2026-02-15"],
      ["?date=2026-01-10&time=08:30", "2026-01-10"],
      ["?date=2026-01-10T08:30", "2026-01-10"],
      ["?date=yesterday", "2026-02-15"],
    ].map(([search, date]): [string, string, Record<string, object>] => [
      "day-in-review",
      search,
      {
        getDayInReviewData: { date },
        getChartData: {
          startTime: Date.parse(`${date}T00:00:00+14:00`),
          endTime: Date.parse(`${date}T00:00:00+14:00`) + 24 * 60 * 60_000,
          intervalMinutes: 5,
        },
      },
    ]),
    [
      "readings",
      "",
      {
        getReportRange: SEVEN_DAYS,
        getChartData: {
          startTime: Date.parse("2026-02-01T00:00:00Z"),
          endTime: Date.parse("2026-02-15T00:00:00Z"),
          intervalMinutes: 5,
        },
      },
    ],
    ["steps", "", { getActogramRange: FORTNIGHT }],
    // A link that names only a number of days asks for the days it stands for, as the page does.
    ["treatments", "?days=7&isDefault=false", { getTreatmentsData: { days: 7, ...SEVEN_DAYS } }],
    ["heart-rate", "", { getActogramRange: FORTNIGHT }],
    ["treatments", "", { getTreatmentsData: { days: 7, ...SEVEN_DAYS } }],
    ["battery", "", { getBatteryReportData: { ...SEVEN_DAYS, cycleLimit: 50 } }],
    ["data-quality/gaps", "", { getGlucoseGapsReport: { days: 14, ...FORTNIGHT } }],
    ["data-quality/sensor-integrity", "", { getDataQualityReport: { days: 14, ...FORTNIGHT } }],
    [
      "loop-analysis/recurring-events",
      "?profile=Weekend&excludeIllness=false",
      {
        getEnvelope: { ...LOOP, profileName: "Weekend", excludeIllness: false },
        getRecurringEvents: { ...LOOP, profileName: "Weekend", excludeIllness: false },
      },
    ],
    [
      "loop-analysis/daily-profile",
      "?compare=custom&compareFrom=2026-01-01&compareTo=2026-01-14&weekdays=1,3",
      {
        getEnvelope: COMPARED,
        getDailyProfile: COMPARED,
      },
    ],
    ["loop-analysis/loop-health", "", { getEnvelope: LOOP, getLoopHealth: LOOP }],
    ["loop-analysis/prediction-accuracy", "", { getEnvelope: LOOP, getPredictionAccuracy: LOOP }],
    ["loop-analysis/settings-evidence", "", { getEnvelope: LOOP, getSettingsEvidence: LOOP }],
    [
      "loop-analysis/meals-and-events",
      "?anchor1=Meal&minGrams1=20",
      {
        getEnvelope: LOOP,
        getEventResponse: eventResponseQuery(
          LOOP,
          readEventResponse(new URLSearchParams("anchor1=Meal&minGrams1=20"))
        ),
      },
    ],
  ])("are the ones %s asks for", async (report, search, asked) => {
    const opening = await open(`/(authenticated)/reports/${report}` as RouteId, search);

    expect(Object.keys(opening?.answers ?? {}).sort()).toEqual(
      Object.entries(asked)
        .map(([name, arg]) => openingKey(name, arg))
        .sort()
    );
  });

  it("are the night's own on the page of one night", async () => {
    const opening = await open("/(authenticated)/reports/sleep/[date]", "", {
      params: { date: "2026-02-10" },
    });

    expect(Object.keys(opening?.answers ?? {})).toEqual([
      openingKey("getSingleNightByDate", { date: "2026-02-10" }),
    ]);
    expect(reads.nights.getSingleNightByDate).toHaveBeenCalledExactlyOnceWith("2026-02-10");
  });

  it.each([
    ["with", ["glucose.read", "reports.read"], true],
    ["without", ["reports.read"], false],
  ])("are the overview's own for a viewer %s its scopes", async (_, scopes, read) => {
    const viewer = { isAuthenticated: true, isShareHost: false, effectivePermissions: scopes };

    const opening = await open("/(authenticated)/reports", "", { viewer });

    expect(opening !== null).toBe(read);
    expect(reads.reports.getReportRange.mock.calls.length > 0).toBe(read);
  });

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

  it.each([
    ["every year with data", [2025, 2024]],
    ["this year when none has data", []],
  ])("cover the eHbA1c of %s, read once the years are known", async (_, years) => {
    reads.overviews.getAvailableYears.mockResolvedValue({ years });
    reads.overviews.getEHbA1cTimeline.mockImplementation(async (arg) => arg);

    const opening = await open("/(authenticated)/reports/ehba1c");

    await expect(opening?.answers[openingKey("getEHbA1cTimelines")]).resolves.toEqual(
      (years.length ? years : [2026]).map((year) => ({ year }))
    );
    expect(reads.overviews.getAvailableYears).toHaveBeenCalledOnce();
  });

  it("do not hold the eHbA1c's document until the years are known", async () => {
    reads.overviews.getAvailableYears.mockReturnValueOnce(new Promise(() => {}));

    const opening = await open("/(authenticated)/reports/ehba1c");

    expect(opening?.answers[openingKey("getEHbA1cTimelines")]).toBeInstanceOf(Promise);
  });

  it("are null for the eHbA1c when the years cannot be read", async () => {
    vi.spyOn(console, "error").mockImplementation(() => {});
    reads.overviews.getAvailableYears.mockRejectedValueOnce(new Error("down"));

    const opening = await open("/(authenticated)/reports/ehba1c");

    await expect(opening?.answers[openingKey("getAvailableYears")]).resolves.toBeNull();
    await expect(opening?.answers[openingKey("getEHbA1cTimelines")]).resolves.toBeNull();
    expect(reads.overviews.getEHbA1cTimeline).not.toHaveBeenCalled();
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
