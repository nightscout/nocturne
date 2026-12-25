import { afterAll, afterEach, beforeAll, beforeEach, describe, expect, it, vi } from "vitest";

const hoisted = vi.hoisted(() => ({
  locals: {} as object,
  actogram: vi.fn(),
  battery: vi.fn(),
  basalAnalysis: vi.fn(),
  hourlyDelivery: vi.fn(),
  insulinDelivery: vi.fn(),
  dailyBasalBolus: vi.fn(),
  punchCard: vi.fn(),
  siteChangeImpact: vi.fn(),
  sensorGlucose: vi.fn(),
  sensorIntegrity: vi.fn(),
  sensorIntegrityTrace: vi.fn(),
}));

vi.mock("$app/server", () => ({
  getRequestEvent: () => ({ locals: hoisted.locals }),
  query: (schemaOrFn: unknown, fn?: unknown) => fn ?? schemaOrFn,
}));

const { getActogramRange } = await import("./actogram.remote");
const { getBatteryReportData } = await import("./battery.remote");
const {
  getBasalAnalysisReport,
  getDailyBasalBolusReport,
  getDataQualityReport,
  getHourlyDeliveryReport,
  getInsulinDeliveryReport,
  getReportDays,
  getReportRange,
  getSiteChangeImpactReport,
} = await import("./reports.remote");

function patientIn(timezone: string | null) {
  hoisted.actogram.mockReset().mockResolvedValue({});
  hoisted.battery.mockReset().mockResolvedValue([]);
  hoisted.basalAnalysis.mockReset().mockResolvedValue({});
  hoisted.hourlyDelivery.mockReset().mockResolvedValue({});
  hoisted.insulinDelivery.mockReset().mockResolvedValue({});
  hoisted.dailyBasalBolus.mockReset().mockResolvedValue({});
  hoisted.punchCard.mockReset().mockResolvedValue({});
  hoisted.siteChangeImpact.mockReset().mockResolvedValue({});
  hoisted.sensorGlucose.mockReset().mockResolvedValue({ data: [] });
  hoisted.sensorIntegrity.mockReset().mockResolvedValue({});
  hoisted.sensorIntegrityTrace.mockReset().mockResolvedValue([]);
  hoisted.locals = {
    apiClient: {
      patientTimezone: { getPatientTimezone: async () => ({ timezone }) },
      actogram: { getActogram: hoisted.actogram },
      statistics: {
        getBasalAnalysis: hoisted.basalAnalysis,
        getHourlyInsulinDelivery: hoisted.hourlyDelivery,
        getInsulinDeliveryStatistics: hoisted.insulinDelivery,
        getDailyBasalBolusRatios: hoisted.dailyBasalBolus,
        getPunchCardData: hoisted.punchCard,
        getSiteChangeImpact: hoisted.siteChangeImpact,
      },
      sensorGlucose: { getAll: hoisted.sensorGlucose },
      sensorIntegrity: { analyze: hoisted.sensorIntegrity, getTrace: hoisted.sensorIntegrityTrace },
      battery: {
        getBatteryStatistics: hoisted.battery,
        getChargeCycles: hoisted.battery,
        getBatteryReadings: hoisted.battery,
      },
    },
  };
}

const FORTNIGHT = { from: "2025-06-01", to: "2025-06-14" };

describe("report reads of picked days", () => {
  const viewerZone = process.env.TZ;

  beforeAll(() => {
    process.env.TZ = "Pacific/Auckland";
  });

  afterAll(() => {
    if (viewerZone === undefined) delete process.env.TZ;
    else process.env.TZ = viewerZone;
  });

  beforeEach(() => patientIn("Europe/London"));

  describe("the actogram", () => {
    it("reads a London patient's 14 days from London midnight to the last London millisecond", async () => {
      await getActogramRange(FORTNIGHT);

      const [, , summaryStart, summaryEnd] = hoisted.actogram.mock.calls[0];
      expect(summaryStart).toBe(Date.parse("2025-05-31T23:00:00.000Z"));
      expect(summaryEnd).toBe(Date.parse("2025-06-14T23:00:00.000Z"));
    });

    it("pads the fetched window by whole patient days either side", async () => {
      await getActogramRange(FORTNIGHT);

      const [start, end] = hoisted.actogram.mock.calls[0];
      expect(start).toBe(Date.parse("2025-05-17T23:00:00.000Z"));
      expect(end).toBe(Date.parse("2025-06-28T22:59:59.999Z"));
    });

    it("pads by patient days when the padding crosses a daylight saving change", async () => {
      await getActogramRange({ from: "2025-04-07", to: "2025-04-20" });

      const [start, end] = hoisted.actogram.mock.calls[0];
      expect(start).toBe(Date.parse("2025-03-24T00:00:00.000Z"));
      expect(end).toBe(Date.parse("2025-05-04T22:59:59.999Z"));
    });

    it("hands the page the range it summarised", async () => {
      const data = await getActogramRange(FORTNIGHT);

      expect(data.range).toEqual({
        from: Date.parse("2025-05-31T23:00:00.000Z"),
        to: Date.parse("2025-06-14T22:59:59.999Z"),
      });
    });

    it("reads UTC days when no zone names the patient", async () => {
      patientIn(null);

      await getActogramRange(FORTNIGHT);

      const [start, end, summaryStart, summaryEnd] = hoisted.actogram.mock.calls[0];
      expect(summaryStart).toBe(Date.parse("2025-06-01T00:00:00.000Z"));
      expect(summaryEnd).toBe(Date.parse("2025-06-15T00:00:00.000Z"));
      expect(start).toBe(Date.parse("2025-05-18T00:00:00.000Z"));
      expect(end).toBe(Date.parse("2025-06-28T23:59:59.999Z"));
    });
  });

  describe("the battery report", () => {
    it("reads a London patient's 14 days from London midnight to the last London millisecond", async () => {
      await getBatteryReportData(FORTNIGHT);

      for (const [, from, to] of hoisted.battery.mock.calls) {
        expect(from).toBe("2025-05-31T23:00:00.000Z");
        expect(to).toBe("2025-06-14T22:59:59.999Z");
      }
      expect(hoisted.battery).toHaveBeenCalledTimes(3);
    });

    it("reads UTC days when no zone names the patient", async () => {
      patientIn(null);

      await getBatteryReportData(FORTNIGHT);

      for (const [, from, to] of hoisted.battery.mock.calls) {
        expect(from).toBe("2025-06-01T00:00:00.000Z");
        expect(to).toBe("2025-06-14T23:59:59.999Z");
      }
    });
  });

  describe("the basal analysis report", () => {
    it("reads a London patient's 14 days from London midnight to the last London millisecond", async () => {
      await getBasalAnalysisReport(FORTNIGHT);
      await getHourlyDeliveryReport(FORTNIGHT);

      for (const read of [hoisted.basalAnalysis, hoisted.hourlyDelivery]) {
        expect(read).toHaveBeenCalledWith("2025-05-31T23:00:00.000Z", "2025-06-14T22:59:59.999Z");
      }
    });

    it("reads UTC days when no zone names the patient", async () => {
      patientIn(null);

      await getBasalAnalysisReport(FORTNIGHT);
      await getHourlyDeliveryReport(FORTNIGHT);

      for (const read of [hoisted.basalAnalysis, hoisted.hourlyDelivery]) {
        expect(read).toHaveBeenCalledWith("2025-06-01T00:00:00.000Z", "2025-06-14T23:59:59.999Z");
      }
    });
  });

  describe("the insulin delivery report", () => {
    const reads = () => [hoisted.insulinDelivery, hoisted.dailyBasalBolus, hoisted.hourlyDelivery];

    async function readFortnight() {
      await getInsulinDeliveryReport(FORTNIGHT);
      await getDailyBasalBolusReport(FORTNIGHT);
      await getHourlyDeliveryReport(FORTNIGHT);
    }

    it("reads a London patient's 14 days from London midnight to the last London millisecond", async () => {
      await readFortnight();

      for (const read of reads()) {
        expect(read.mock.calls[0].slice(0, 2)).toEqual([
          "2025-05-31T23:00:00.000Z",
          "2025-06-14T22:59:59.999Z",
        ]);
      }
    });

    it("reads UTC days when no zone names the patient", async () => {
      patientIn(null);

      await readFortnight();

      for (const read of reads()) {
        expect(read.mock.calls[0].slice(0, 2)).toEqual([
          "2025-06-01T00:00:00.000Z",
          "2025-06-14T23:59:59.999Z",
        ]);
      }
    });
  });

  describe("the site change impact report", () => {
    it("asks for the analysis of the patient's days and moves no reading itself", async () => {
      hoisted.siteChangeImpact.mockResolvedValue({ siteChangeCount: 4 });

      expect(await getSiteChangeImpactReport(FORTNIGHT)).toEqual({ siteChangeCount: 4 });

      expect(hoisted.siteChangeImpact.mock.calls[0].slice(0, 2)).toEqual([
        "2025-05-31T23:00:00.000Z",
        "2025-06-14T22:59:59.999Z",
      ]);
      expect(hoisted.sensorGlucose).not.toHaveBeenCalled();
    });
  });

  describe("the sensor integrity report", () => {
    it("draws the readings the analysis read, over the same days", async () => {
      const trace = [{ mills: 1, mgdl: 100, startsRun: true }];
      hoisted.sensorIntegrityTrace.mockResolvedValue(trace);

      const { entries } = await getDataQualityReport(FORTNIGHT);

      expect(entries).toEqual(trace);
      expect(hoisted.sensorIntegrityTrace.mock.calls[0].slice(0, 2)).toEqual(
        hoisted.sensorIntegrity.mock.calls[0].slice(0, 2)
      );
      expect(hoisted.sensorGlucose).not.toHaveBeenCalled();
    });
  });

  describe("the readings range", () => {
    it("spans a London patient's 14 days from London midnight to the last London millisecond", async () => {
      expect(await getReportRange(FORTNIGHT)).toEqual({
        startDate: "2025-05-31T23:00:00.000Z",
        endDate: "2025-06-14T22:59:59.999Z",
        reachesToday: expect.any(Boolean),
      });
    });

    it("spans UTC days when no zone names the patient", async () => {
      patientIn(null);

      expect(await getReportRange(FORTNIGHT)).toEqual({
        startDate: "2025-06-01T00:00:00.000Z",
        endDate: "2025-06-14T23:59:59.999Z",
        reachesToday: expect.any(Boolean),
      });
    });

    describe("whether it reaches the patient's today", () => {
      afterEach(() => vi.useRealTimers());

      it.each([
        ["a range ending yesterday", "2025-06-13", false],
        ["a range ending today", "2025-06-14", true],
        ["a range ending tomorrow", "2025-06-15", true],
      ])("is decided by days, for %s", async (_name, to, expected) => {
        vi.useFakeTimers({ now: new Date("2025-06-14T10:30:00.000Z") });

        expect((await getReportRange({ from: "2025-06-01", to })).reachesToday).toBe(expected);
      });

      it("reads today in the patient's zone: past midnight in London while UTC is still the 14th", async () => {
        vi.useFakeTimers({ now: new Date("2025-06-14T23:30:00.000Z") });
        const reaches = async (to: string) =>
          (await getReportRange({ from: "2025-06-01", to })).reachesToday;

        expect(await reaches("2025-06-14")).toBe(false);
        expect(await reaches("2025-06-15")).toBe(true);
        patientIn(null);
        expect(await reaches("2025-06-14")).toBe(true);
      });
    });
  });

  describe("the days of a report", () => {
    afterEach(() => vi.useRealTimers());

    it("reads the patient's last 14 days when the viewer's date is already the next day", async () => {
      vi.useFakeTimers({ now: new Date("2025-06-14T20:00:00.000Z") });

      await getReportDays({ days: 14 });

      expect(hoisted.punchCard).toHaveBeenCalledWith("2025-06-01", "2025-06-14");
    });

    it("reads the picked days as they are", async () => {
      await getReportDays(FORTNIGHT);

      expect(hoisted.punchCard).toHaveBeenCalledWith("2025-06-01", "2025-06-14");
    });
  });
});
