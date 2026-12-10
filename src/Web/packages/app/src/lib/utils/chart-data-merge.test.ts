import { describe, it, expect } from "vitest";
import { mergeChartData, replaceWindow } from "./chart-data-merge";
import type { TransformedChartData } from "@nocturne/charts/core";
import {
  MissingTherapySetting,
  resolveChartThresholds,
} from "@nocturne/charts/core";

function thresholds(
  overrides: Partial<TransformedChartData["thresholds"]> = {}
): TransformedChartData["thresholds"] {
  return { ...resolveChartThresholds(), ...overrides };
}

// The dashboard loads the most recent 6 hours blocking and streams hours 6→48
// in a second payload, then merges the two. Anything the merge forgets is
// silently truncated to the 6-hour window, so these tests assert on the
// collections rather than on the merge helpers.
function chartData(
  overrides: Partial<TransformedChartData> = {}
): TransformedChartData {
  return {
    iobSeries: [],
    cobSeries: [],
    basalSeries: [],
    glucoseData: [],
    glucoseGapLimitMinutes: 0,
    invalidGlucoseData: [],
    bolusMarkers: [],
    carbMarkers: [],
    deviceEventMarkers: [],
    bgCheckMarkers: [],
    systemEventMarkers: [],
    trackerMarkers: [],
    basalInjectionMarkers: [],
    pumpModeSpans: [],
    profileSpans: [],
    overrideSpans: [],
    temporaryTargetSpans: [],
    activitySpans: [],
    dataExclusionSpans: [],
    tempBasalSpans: [],
    basalDeliverySpans: [],
    lastPumpSyncMills: null,
    thresholds: thresholds(),
    maxIob: 0,
    minIob: 0,
    maxCob: 0,
    maxBasalRate: 0,
    noInsulinActionTime: false,
    cobMissingSettings: [],
    ...overrides,
  };
}

function injection(id: string, time: string, units: number) {
  return { id, time: new Date(time), units, insulinName: "Lantus" };
}

describe("mergeChartData basal injections", () => {
  it("keeps an injection that only exists in the streamed historical half", () => {
    // A once-daily long-acting dose at 00:16 falls outside the blocking
    // 6-hour window for most of the day, so it only ever arrives streamed.
    const initial = chartData({ basalInjectionMarkers: [] });
    const historical = chartData({
      basalInjectionMarkers: [injection("a", "2026-08-29T00:16:00Z", 22)],
    });

    const merged = mergeChartData(initial, historical);

    expect(merged.basalInjectionMarkers).toHaveLength(1);
    expect(merged.basalInjectionMarkers[0].id).toBe("a");
  });

  it("does not duplicate an injection present in both halves", () => {
    const shared = injection("a", "2026-08-29T00:16:00Z", 22);
    const merged = mergeChartData(
      chartData({ basalInjectionMarkers: [shared] }),
      chartData({ basalInjectionMarkers: [{ ...shared }] })
    );

    // Rendered in an {#each ... (marker.id)} block, so a duplicate id is a crash.
    expect(merged.basalInjectionMarkers).toHaveLength(1);
  });

  it("keeps injections from both halves", () => {
    const merged = mergeChartData(
      chartData({
        basalInjectionMarkers: [injection("late", "2026-08-29T21:00:00Z", 4)],
      }),
      chartData({
        basalInjectionMarkers: [injection("early", "2026-08-29T00:16:00Z", 22)],
      })
    );

    expect(merged.basalInjectionMarkers.map((m) => m.id)).toEqual([
      "early",
      "late",
    ]);
  });
});

describe("mergeChartData glucose axis", () => {
  // The server sizes glucoseYMax to the max SGV in the range it was asked for,
  // so the streamed half can need a taller axis than the blocking half. The
  // chart's yDomain clips above it, which would drop the excursion entirely.
  it("takes the taller glucose axis from either half", () => {
    const merged = mergeChartData(
      chartData({ thresholds: thresholds({ glucoseYMax: 300 }) }),
      chartData({ thresholds: thresholds({ glucoseYMax: 370 }) })
    );

    expect(merged.thresholds.glucoseYMax).toBe(370);
  });

  it("keeps the initial half's other thresholds", () => {
    const merged = mergeChartData(
      chartData({ thresholds: thresholds({ glucoseYMax: 300, low: 70 }) }),
      chartData({ thresholds: thresholds({ glucoseYMax: 280, low: 80 }) })
    );

    expect(merged.thresholds.low).toBe(70);
  });
});

describe("mergeChartData glucose runs", () => {
  const minute = 60_000;
  const reading = (minutes: number, startsRun = false) => ({
    time: new Date(minutes * minute),
    sgv: 100,
    direction: undefined,
    dataSource: undefined,
    color: "",
    startsRun,
  });

  it("starts a run where the two halves meet further apart than the gap limit", () => {
    const merged = mergeChartData(
      chartData({
        glucoseData: [reading(100), reading(105)],
        glucoseGapLimitMinutes: 15,
      }),
      chartData({
        glucoseData: [reading(0), reading(5)],
        glucoseGapLimitMinutes: 15,
      })
    );

    expect(
      merged.glucoseData
        .filter((p) => p.startsRun)
        .map((p) => p.time.getTime() / minute)
    ).toEqual([100]);
  });

  it("joins the halves when the seam is within the gap limit, and keeps the server's own marks", () => {
    const merged = mergeChartData(
      chartData({
        glucoseData: [reading(10), reading(15, true)],
        glucoseGapLimitMinutes: 15,
      }),
      chartData({
        glucoseData: [reading(0), reading(5)],
        glucoseGapLimitMinutes: 15,
      })
    );

    expect(
      merged.glucoseData
        .filter((p) => p.startsRun)
        .map((p) => p.time.getTime() / minute)
    ).toEqual([15]);
  });
});

describe("mergeChartData", () => {
  it("returns the initial payload untouched when nothing streamed", () => {
    const initial = chartData({
      basalInjectionMarkers: [injection("a", "2026-08-29T21:00:00Z", 4)],
    });

    expect(mergeChartData(initial, null)).toBe(initial);
  });

  it("takes the lower IOB floor from either half", () => {
    const merged = mergeChartData(chartData({ minIob: -0.4 }), chartData({ minIob: -1.2 }));

    expect(merged.minIob).toBe(-1.2);
  });
});

describe("readings the sensor marked invalid", () => {
  const reading = (iso: string, sgv: number) => ({
    time: new Date(iso),
    sgv,
    direction: undefined,
    dataSource: undefined,
    startsRun: false,
    color: "",
  });

  it("keeps them from both halves of a merge", () => {
    const merged = mergeChartData(
      chartData({ invalidGlucoseData: [reading("2026-08-29T21:00:00Z", 40)] }),
      chartData({ invalidGlucoseData: [reading("2026-08-29T03:00:00Z", 45)] })
    );

    expect(merged.invalidGlucoseData.map((p) => p.sgv)).toEqual([45, 40]);
  });

  it("refreshes the window and sizes the axis to show them", () => {
    const start = new Date("2026-08-29T10:00:00Z").getTime();
    const current = chartData({
      invalidGlucoseData: [reading("2026-08-29T09:00:00Z", 390), reading("2026-08-29T10:30:00Z", 41)],
      thresholds: thresholds({ glucoseYMax: 300 }),
    });
    const recent = chartData({
      invalidGlucoseData: [reading("2026-08-29T10:35:00Z", 42)],
      thresholds: thresholds({ glucoseYMax: 300 }),
    });

    const replaced = replaceWindow(current, recent, start);

    expect(replaced.invalidGlucoseData.map((p) => p.sgv)).toEqual([390, 42]);
    expect(replaced.thresholds.glucoseYMax).toBe(400);
  });
});

describe("replaceWindow", () => {
  const T = (iso: string) => new Date(iso);
  const start = T("2026-08-29T10:00:00Z").getTime();
  const bolus = (iso: string, insulin: number) => ({ time: T(iso), insulin }) as never;

  describe("the reason an IOB is unknown", () => {
    const point = (iso: string, value: number | null) => ({
      time: T(iso),
      value,
    });

    it("clears when the refreshed window has no unknown IOB", () => {
      const current = chartData({
        iobSeries: [
          point("2026-08-29T09:00:00Z", 1),
          point("2026-08-29T10:30:00Z", null),
        ],
        noInsulinActionTime: true,
      });
      const recent = chartData({
        iobSeries: [point("2026-08-29T10:30:00Z", 1.2)],
      });

      expect(replaceWindow(current, recent, start).noInsulinActionTime).toBe(
        false
      );
    });

    it("holds while an older point outside the window is still unknown", () => {
      const current = chartData({
        iobSeries: [
          point("2026-08-29T09:00:00Z", null),
          point("2026-08-29T10:30:00Z", 1),
        ],
      });
      const recent = chartData({
        iobSeries: [point("2026-08-29T10:30:00Z", 1.2)],
      });

      expect(replaceWindow(current, recent, start).noInsulinActionTime).toBe(
        true
      );
    });

    it("is set by an unknown point the refresh brings", () => {
      const current = chartData({
        iobSeries: [point("2026-08-29T10:30:00Z", 1)],
      });
      const recent = chartData({
        iobSeries: [point("2026-08-29T10:30:00Z", null)],
        noInsulinActionTime: true,
      });

      expect(replaceWindow(current, recent, start).noInsulinActionTime).toBe(
        true
      );
    });
  });

  describe("the reason a COB is unknown", () => {
    const point = (iso: string, value: number | null) => ({
      time: T(iso),
      value,
    });

    it("clears when the refreshed window has no unknown COB", () => {
      const current = chartData({
        cobSeries: [
          point("2026-08-29T09:00:00Z", 10),
          point("2026-08-29T10:30:00Z", null),
        ],
        cobMissingSettings: [MissingTherapySetting.CarbRatio],
      });
      const recent = chartData({
        cobSeries: [point("2026-08-29T10:30:00Z", 12)],
      });

      expect(replaceWindow(current, recent, start).cobMissingSettings).toEqual(
        []
      );
    });

    it("holds while an older point outside the window is still unknown", () => {
      const current = chartData({
        cobSeries: [
          point("2026-08-29T09:00:00Z", null),
          point("2026-08-29T10:30:00Z", 10),
        ],
        cobMissingSettings: [MissingTherapySetting.AbsorptionRate],
      });
      const recent = chartData({
        cobSeries: [point("2026-08-29T10:30:00Z", 12)],
      });

      expect(replaceWindow(current, recent, start).cobMissingSettings).toEqual([
        MissingTherapySetting.AbsorptionRate,
      ]);
    });

    it("lists what either window lacked, in the server's order", () => {
      const current = chartData({
        cobSeries: [
          point("2026-08-29T09:00:00Z", null),
          point("2026-08-29T10:30:00Z", 10),
        ],
        cobMissingSettings: [MissingTherapySetting.AbsorptionRate],
      });
      const recent = chartData({
        cobSeries: [point("2026-08-29T10:30:00Z", null)],
        cobMissingSettings: [
          MissingTherapySetting.AbsorptionRate,
          MissingTherapySetting.InsulinActionTime,
        ],
      });

      expect(replaceWindow(current, recent, start).cobMissingSettings).toEqual([
        MissingTherapySetting.InsulinActionTime,
        MissingTherapySetting.AbsorptionRate,
      ]);
    });
  });

  it("shows a bolus moved within the window once", () => {
    const current = chartData({ bolusMarkers: [bolus("2026-08-29T10:00:00Z", 2)] });
    const recent = chartData({ bolusMarkers: [bolus("2026-08-29T10:05:00Z", 2)] });

    const result = replaceWindow(current, recent, start);

    expect(result.bolusMarkers.map((m) => m.time.toISOString())).toEqual([
      "2026-08-29T10:05:00.000Z",
    ]);
  });

  it("drops a bolus the server no longer returns and keeps older rows", () => {
    const current = chartData({
      bolusMarkers: [bolus("2026-08-29T08:00:00Z", 1), bolus("2026-08-29T11:00:00Z", 3)],
    });

    const result = replaceWindow(current, chartData(), start);

    expect(result.bolusMarkers.map((m) => m.insulin)).toEqual([1]);
  });

  it("keeps an older bolus whose fresh copy falls before the window", () => {
    const withId = (iso: string) => ({ time: T(iso), insulin: 1, treatmentId: "b1" }) as never;
    const current = chartData({ bolusMarkers: [withId("2026-08-29T09:50:00Z")] });
    const recent = chartData({ bolusMarkers: [withId("2026-08-29T09:55:00Z")] });

    const result = replaceWindow(current, recent, start);

    expect(result.bolusMarkers.map((m) => m.time.toISOString())).toEqual([
      "2026-08-29T09:50:00.000Z",
    ]);
  });

  it("does not duplicate a span that began before the window and is still running", () => {
    const span = (startIso: string) => ({
      id: "p1",
      startTime: T(startIso),
      endTime: null,
    }) as never;
    const result = replaceWindow(
      chartData({ pumpModeSpans: [span("2026-08-29T08:00:00Z")] }),
      chartData({ pumpModeSpans: [span("2026-08-29T10:00:00Z")] }),
      start
    );

    expect(result.pumpModeSpans).toHaveLength(1);
  });

  it("lets the scale maxima fall back to the data that remains", () => {
    const point = (iso: string, value: number) => ({ time: T(iso), value });
    const result = replaceWindow(
      chartData({
        iobSeries: [point("2026-08-29T08:00:00Z", 2), point("2026-08-29T11:00:00Z", 9)],
        maxIob: 9,
      }),
      chartData({ iobSeries: [point("2026-08-29T11:00:00Z", 1)], maxIob: 1 }),
      start
    );

    expect(result.maxIob).toBe(2);
  });

  it("keeps the IOB floor at the lowest value that remains", () => {
    const point = (iso: string, value: number) => ({ time: T(iso), value });
    const result = replaceWindow(
      chartData({
        iobSeries: [point("2026-08-29T08:00:00Z", -1.5), point("2026-08-29T11:00:00Z", -3)],
        minIob: -3,
      }),
      chartData({ iobSeries: [point("2026-08-29T11:00:00Z", 1)], minIob: 0 }),
      start
    );

    expect(result.minIob).toBe(-1.5);
  });

  it("keeps the ceiling the server sent when only one half has one, and none when neither does", () => {
    const merged = (initial: number | null, historical: number | null) =>
      mergeChartData(
        chartData({ thresholds: thresholds({ glucoseYMax: initial }) }),
        chartData({ thresholds: thresholds({ glucoseYMax: historical }) })
      ).thresholds.glucoseYMax;

    expect(merged(null, 370)).toBe(370);
    expect(merged(300, null)).toBe(300);
    expect(merged(null, null)).toBeNull();
  });

  it("sends no ceiling for a fresh window the server sent none for", () => {
    const result = replaceWindow(
      chartData({ thresholds: thresholds({ glucoseYMax: 400 }) }),
      chartData({ thresholds: thresholds({ glucoseYMax: null }) }),
      start
    );

    expect(result.thresholds.glucoseYMax).toBeNull();
  });

  it("keeps the basal axis over a scheduled rate in the older part of the series", () => {
    const basal = (iso: string, rate: number, scheduledRate: number) =>
      ({ timestamp: T(iso).getTime(), rate, scheduledRate }) as never;
    const current = chartData({
      basalSeries: [
        basal("2026-08-29T08:00:00Z", 0.5, 2.4),
        basal("2026-08-29T11:00:00Z", 0.6, 0.8),
      ],
      maxBasalRate: 2.4,
    });
    const recent = chartData({
      basalSeries: [basal("2026-08-29T11:00:00Z", 0.7, 0.8)],
      maxBasalRate: 0.8,
    });

    expect(replaceWindow(current, recent, start).maxBasalRate).toBe(2.4);
  });

  it("sizes the glucose axis from the fresh response and the readings that remain", () => {
    const reading = (iso: string, sgv: number) =>
      ({ time: T(iso), sgv, color: "" }) as never;
    const result = replaceWindow(
      chartData({
        glucoseData: [reading("2026-08-29T08:00:00Z", 330), reading("2026-08-29T11:00:00Z", 400)],
        thresholds: thresholds({ glucoseYMax: 400 }),
      }),
      chartData({ thresholds: thresholds({ glucoseYMax: 300 }) }),
      start
    );

    // The 400 reading sat in the replaced window; 330 plus the server's 20 of headroom remains.
    expect(result.thresholds.glucoseYMax).toBe(350);
  });

  it("ignores fresh rows before the window so a start mismatch cannot duplicate them", () => {
    const early = bolus("2026-08-29T09:58:00Z", 2);
    const result = replaceWindow(
      chartData({ bolusMarkers: [early] }),
      chartData({ bolusMarkers: [early, bolus("2026-08-29T10:01:00Z", 3)] }),
      start
    );

    expect(result.bolusMarkers.map((m) => m.insulin)).toEqual([2, 3]);
  });

  it("draws a treatment moved from before the window into it once", () => {
    const marker = (iso: string, treatmentId: string) =>
      ({ time: T(iso), insulin: 2, treatmentId }) as never;
    const result = replaceWindow(
      chartData({ bolusMarkers: [marker("2026-08-29T03:00:00Z", "t1")] }),
      chartData({ bolusMarkers: [marker("2026-08-29T11:00:00Z", "t1")] }),
      start
    );

    expect(result.bolusMarkers.map((m) => m.treatmentId)).toEqual(["t1"]);
    expect(result.bolusMarkers[0].time.toISOString()).toBe("2026-08-29T11:00:00.000Z");
  });

  it("does the same for markers keyed by id", () => {
    const tracker = (iso: string, id: string) => ({ id, time: T(iso) }) as never;
    const result = replaceWindow(
      chartData({ trackerMarkers: [tracker("2026-08-29T03:00:00Z", "k1")] }),
      chartData({ trackerMarkers: [tracker("2026-08-29T11:00:00Z", "k1")] }),
      start
    );

    expect(result.trackerMarkers).toHaveLength(1);
  });

  it("keeps older markers whose ids are empty", () => {
    const marker = (iso: string) => ({ time: T(iso), insulin: 1, treatmentId: "" }) as never;
    const result = replaceWindow(
      chartData({ bolusMarkers: [marker("2026-08-29T03:00:00Z")] }),
      chartData({ bolusMarkers: [marker("2026-08-29T11:00:00Z")] }),
      start
    );

    expect(result.bolusMarkers).toHaveLength(2);
  });
});

describe("mergeChartData treatments across the boundary", () => {
  const marker = (iso: string, treatmentId: string) =>
    ({ time: new Date(iso), insulin: 2, treatmentId }) as never;

  it("draws a treatment that moved across the boundary between the two fetches once", () => {
    const merged = mergeChartData(
      chartData({ bolusMarkers: [marker("2026-08-29T10:00:00Z", "t1")] }),
      chartData({ bolusMarkers: [marker("2026-08-29T04:00:00Z", "t1")] })
    );

    expect(merged.bolusMarkers).toHaveLength(1);
  });

  it("keeps historical markers that have no id", () => {
    const merged = mergeChartData(
      chartData({ bolusMarkers: [marker("2026-08-29T10:00:00Z", "")] }),
      chartData({ bolusMarkers: [marker("2026-08-29T04:00:00Z", "")] })
    );

    expect(merged.bolusMarkers).toHaveLength(2);
  });
});

describe("one copy of an id on each side of the boundary", () => {
  type Lists =
    | "bolusMarkers"
    | "carbMarkers"
    | "bgCheckMarkers"
    | "deviceEventMarkers"
    | "systemEventMarkers"
    | "trackerMarkers"
    | "basalInjectionMarkers";
  const cases: { list: Lists; key: "treatmentId" | "id" }[] = [
    { list: "bolusMarkers", key: "treatmentId" },
    { list: "carbMarkers", key: "treatmentId" },
    { list: "bgCheckMarkers", key: "treatmentId" },
    { list: "deviceEventMarkers", key: "treatmentId" },
    { list: "systemEventMarkers", key: "id" },
    { list: "trackerMarkers", key: "id" },
    { list: "basalInjectionMarkers", key: "id" },
  ];
  const row = (key: string, iso: string) => ({ [key]: "x1", time: new Date(iso) }) as never;
  const boundary = new Date("2026-08-29T10:00:00Z").getTime();

  it.each(cases)("replaceWindow keeps one $list row", ({ list, key }) => {
    const result = replaceWindow(
      chartData({ [list]: [row(key, "2026-08-29T03:00:00Z")] }),
      chartData({ [list]: [row(key, "2026-08-29T11:00:00Z")] }),
      boundary
    );

    expect(result[list]).toHaveLength(1);
  });

  it.each(cases)("mergeChartData keeps one $list row", ({ list, key }) => {
    const merged = mergeChartData(
      chartData({ [list]: [row(key, "2026-08-29T11:00:00Z")] }),
      chartData({ [list]: [row(key, "2026-08-29T03:00:00Z")] })
    );

    expect(merged[list]).toHaveLength(1);
  });
});

describe("a meal with an offset carb marker", () => {
  const parent = (iso: string, treatmentId = "meal1") =>
    ({ time: new Date(iso), carbs: 40, treatmentId }) as never;
  const offset = (iso: string, treatmentId = "meal1") =>
    ({ time: new Date(iso), carbs: 15, treatmentId, isOffset: true }) as never;
  const boundary = new Date("2026-08-29T10:00:00Z").getTime();
  const times = (markers: { time: Date }[]) =>
    markers.map((m) => m.time.toISOString().slice(11, 16)).sort();

  it("replaceWindow keeps a later offset whose meal is before the refresh line", () => {
    const result = replaceWindow(
      chartData({ carbMarkers: [parent("2026-08-29T09:50:00Z"), offset("2026-08-29T10:20:00Z")] }),
      chartData(),
      boundary
    );

    expect(times(result.carbMarkers)).toEqual(["09:50", "10:20"]);
  });

  it("replaceWindow keeps an earlier offset whose meal is after the refresh line once", () => {
    const rows = [parent("2026-08-29T10:10:00Z"), offset("2026-08-29T09:40:00Z")];
    const result = replaceWindow(
      chartData({ carbMarkers: rows }),
      chartData({ carbMarkers: rows }),
      boundary
    );

    expect(times(result.carbMarkers)).toEqual(["09:40", "10:10"]);
  });

  it("replaceWindow drops an earlier offset with its deleted meal", () => {
    const result = replaceWindow(
      chartData({
        carbMarkers: [parent("2026-08-29T10:10:00Z"), offset("2026-08-29T09:40:00Z")],
      }),
      chartData(),
      boundary
    );

    expect(result.carbMarkers).toHaveLength(0);
  });

  it("replaceWindow moves an offset with its meal", () => {
    const result = replaceWindow(
      chartData({ carbMarkers: [parent("2026-08-29T09:50:00Z"), offset("2026-08-29T10:20:00Z")] }),
      chartData({ carbMarkers: [parent("2026-08-29T10:30:00Z"), offset("2026-08-29T11:00:00Z")] }),
      boundary
    );

    expect(times(result.carbMarkers)).toEqual(["10:30", "11:00"]);
  });

  it("mergeChartData keeps an earlier offset whose meal is in the recent half", () => {
    const merged = mergeChartData(
      chartData({ carbMarkers: [parent("2026-08-29T10:10:00Z"), offset("2026-08-29T09:40:00Z")] }),
      chartData({
        carbMarkers: [
          parent("2026-08-29T08:00:00Z", "meal0"),
          offset("2026-08-29T08:30:00Z", "meal0"),
        ],
      })
    );

    expect(times(merged.carbMarkers)).toEqual(["08:00", "08:30", "09:40", "10:10"]);
  });

  it("mergeChartData keeps an offset that lands on the same minute as another carb entry", () => {
    const merged = mergeChartData(
      chartData({
        carbMarkers: [parent("2026-08-29T10:30:00Z", "snack")],
      }),
      chartData({ carbMarkers: [parent("2026-08-29T10:00:00Z"), offset("2026-08-29T10:30:00Z")] })
    );

    expect(merged.carbMarkers).toHaveLength(3);
  });

  it("mergeChartData drops the older copy of a meal moved across the boundary, offset included", () => {
    const merged = mergeChartData(
      chartData({ carbMarkers: [parent("2026-08-29T10:10:00Z"), offset("2026-08-29T10:40:00Z")] }),
      chartData({ carbMarkers: [parent("2026-08-29T09:50:00Z"), offset("2026-08-29T10:20:00Z")] })
    );

    expect(times(merged.carbMarkers)).toEqual(["10:10", "10:40"]);
  });

  it("mergeChartData still drops a true duplicate offset", () => {
    const merged = mergeChartData(
      chartData({ carbMarkers: [offset("2026-08-29T10:20:00Z")] }),
      chartData({ carbMarkers: [offset("2026-08-29T10:20:00Z")] })
    );

    expect(merged.carbMarkers).toHaveLength(1);
  });
});

describe("a moment shared by two markers with ids", () => {
  it("mergeChartData keeps both when the ids differ", () => {
    const bolus = (id: string, iso: string) =>
      ({ time: new Date(iso), insulin: 1, treatmentId: id }) as never;
    const merged = mergeChartData(
      chartData({ bolusMarkers: [bolus("a", "2026-08-29T10:00:00Z")] }),
      chartData({ bolusMarkers: [bolus("b", "2026-08-29T10:00:00Z")] })
    );

    expect(merged.bolusMarkers).toHaveLength(2);
  });
});

describe("spans without an id", () => {
  const span = (iso: string) => ({ id: "", startTime: new Date(iso), endTime: null }) as never;
  const boundary = new Date("2026-08-29T10:00:00Z").getTime();

  it("mergeChartData keeps every one", () => {
    const merged = mergeChartData(
      chartData({ pumpModeSpans: [span("2026-08-29T11:00:00Z")] }),
      chartData({ pumpModeSpans: [span("2026-08-29T04:00:00Z"), span("2026-08-29T05:00:00Z")] })
    );

    expect(merged.pumpModeSpans).toHaveLength(3);
  });

  it("replaceWindow keeps older ones beside the fresh ones", () => {
    const result = replaceWindow(
      chartData({ pumpModeSpans: [span("2026-08-29T04:00:00Z"), span("2026-08-29T05:00:00Z")] }),
      chartData({ pumpModeSpans: [span("2026-08-29T11:00:00Z")] }),
      boundary
    );

    expect(result.pumpModeSpans).toHaveLength(3);
  });
});
