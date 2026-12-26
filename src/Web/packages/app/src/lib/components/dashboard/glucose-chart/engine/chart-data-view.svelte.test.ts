import { afterEach, describe, expect, it, vi } from "vitest";
import { flushSync } from "svelte";
import {
  BasalDeliveryOrigin,
  StateSpanCategory,
  type DashboardChartData,
} from "@nocturne/api-client";
import { transformChartData } from "@nocturne/charts/core";
import { PUMP_SYNC_STALE_MS } from "@nocturne/charts/core";
import {
  createChartDataView,
  createStaticChartView,
  profileSpanName,
  type ChartDataView,
} from "@nocturne/charts";
import type { TransformedChartData } from "@nocturne/charts/core";

const MINUTE = 60_000;
const FROM = Date.UTC(2026, 0, 6, 0, 0);
const TO = FROM + 6 * 60 * MINUTE;
const at = (minutes: number) => FROM + minutes * MINUTE;
const date = (minutes: number) => new Date(at(minutes));

const roots: Array<() => void> = [];

function engineFor(
  dto: Partial<DashboardChartData>,
  onSettled?: () => void,
  now?: number
): ChartDataView {
  let engine!: ChartDataView;
  roots.push(
    $effect.root(() => {
      engine = createStaticChartView({
        data: transformChartData({
          maxBasalRate: 0,
          maxIob: 0,
          minIob: 0,
          maxCob: 0,
          ...dto,
        }),
        range: { from: new Date(FROM), to: new Date(TO) },
        onSettled,
        now,
      });
    })
  );
  flushSync();
  return engine;
}

afterEach(() => {
  while (roots.length) roots.pop()!();
});

describe("createStaticChartView", () => {
  it("names the window it was given and settles once", () => {
    const onSettled = vi.fn();
    const engine = engineFor({ glucoseData: [{ time: at(0), sgv: 100 }] }, onSettled);

    expect(onSettled).toHaveBeenCalledTimes(1);
    expect(engine.lookbackHours).toBe(6);
    expect(engine.nowMinute).toBe(TO);
    expect(engine.fullXDomain.from.getTime()).toBe(FROM);
    expect(engine.displayDateRangeWithPredictions.to.getTime()).toBe(TO);
    expect(engine.predictionData).toBeNull();
    expect(engine.effectiveShowPredictions).toBe(false);
    expect(engine.predictionError).toBeNull();
    expect(engine.chartDataError).toBeNull();
  });

  it("takes the median of an even count as the mean of the middle two", () => {
    const engine = engineFor({
      glucoseData: [80, 120, 100, 200].map((sgv, i) => ({ time: at(i * 5), sgv })),
    });
    expect(engine.medianGlucose).toBe(110);
    expect(engineFor({}).medianGlucose).toBe(100);
  });

  it("scales the basal axis to the server's maximum rate, not a default", () => {
    expect(engineFor({ maxBasalRate: 1.7 }).maxBasalRate).toBe(1.7);
    expect(engineFor({ maxBasalRate: 0 }).maxBasalRate).toBe(0);
  });

  it("clips spans to the window and drops those outside it", () => {
    const engine = engineFor({
      profileSpans: [
        {
          startMills: at(-60),
          endMills: at(30),
          state: "fallback",
          profileActivation: {
            baseProfileName: "Weekday@@@@@1700000000000",
            displayName: "Weekday",
            percentage: 110,
            timeshiftHours: 1,
          },
        },
        { startMills: at(30), state: "Weekend" },
        { startMills: at(-120), endMills: at(-60), state: "Gone" },
      ],
      tempBasalSpans: [
        { startMills: at(10), endMills: at(40), metadata: { absolute: 0.4, percent: 50 } },
        { startMills: at(50), endMills: at(60), metadata: { rate: "not a number" } },
      ],
    });

    const [weekday, weekend] = engine.displayProfileSpans;
    expect(engine.displayProfileSpans).toHaveLength(2);
    expect(profileSpanName(weekday, "en")).toBe("Weekday 110% +1h");
    expect(profileSpanName(weekday, "de-DE")).toBe("Weekday 110 % +1h");
    expect(weekday.displayStart.getTime()).toBe(FROM);
    expect(profileSpanName(weekend, "en")).toBe("Weekend");
    expect(weekend.displayEnd.getTime()).toBe(TO);

    expect(engine.displayTempBasalSpans.map((s) => [s.rate, s.percent])).toEqual([
      [0.4, 50],
      [null, null],
    ]);
  });

  it("clips temporary targets to the window and finds the active one", () => {
    const engine = engineFor({
      temporaryTargetSpans: [
        { id: "hypo", startMills: at(-30), endMills: at(30), low: 160, high: 160 },
        { id: "eating-soon", startMills: at(300), low: 72, high: 72, reason: "Eating Soon" },
        { id: "gone", startMills: at(-120), endMills: at(-60), low: 90, high: 100 },
      ],
    });

    expect(engine.displayTemporaryTargetSpans.map((t) => t.id)).toEqual(["hypo", "eating-soon"]);
    const [hypo, eatingSoon] = engine.displayTemporaryTargetSpans;
    expect(hypo.displayStart.getTime()).toBe(FROM);
    expect(eatingSoon.displayEnd.getTime()).toBe(TO);
    expect(engine.finders.findActiveTemporaryTarget(date(10))?.id).toBe("hypo");
    expect(engine.finders.findActiveTemporaryTarget(date(100))).toBeUndefined();
    expect(engine.finders.findActiveTemporaryTarget(date(320))).toMatchObject({
      low: 72,
      high: 72,
      reason: "Eating Soon",
    });
  });

  it("finds what is active or nearby at a time", () => {
    const engine = engineFor({
      glucoseData: [0, 5, 10].map((m) => ({ time: at(m), sgv: 100 + m })),
      bolusMarkers: [{ time: at(20), insulin: 2 }],
      carbMarkers: [{ time: at(22), carbs: 30 }],
      bgCheckMarkers: [{ time: at(23), glucose: 126 }],
      deviceEventMarkers: [{ time: at(24) }],
      systemEventMarkers: [{ time: at(26) }, { time: at(-30) }],
      basalSeries: [
        { timestamp: at(0), rate: 0.8 },
        { timestamp: at(60), rate: 1.2 },
      ],
      pumpModeSpans: [{ startMills: at(0), endMills: at(60), state: "Manual" }],
      overrideSpans: [{ startMills: at(10), endMills: at(20), state: "Exercise" }],
      activitySpans: [
        { startMills: at(0), endMills: at(30), state: "Walk" },
        { startMills: at(15), endMills: at(45), state: "Run" },
      ],
      basalDeliverySpans: [{ startMills: at(0), endMills: at(90), rate: 0.8 }],
    });
    const { finders } = engine;

    expect(finders.findNearbyBolus(date(21))?.insulin).toBe(2);
    expect(finders.findNearbyCarbs(date(21))?.carbs).toBe(30);
    expect(finders.findNearbyBgCheck(date(21))?.glucose).toBe(126);
    expect(finders.findNearbyBgCheck(date(40))).toBeUndefined();
    expect(finders.findNearbyDeviceEvent(date(30))).toBeUndefined();
    expect(finders.findNearbyDeviceEvent(date(25))).toBeDefined();
    expect(finders.findNearbySystemEvent(date(27))).toBeDefined();
    expect(engine.displaySystemEvents).toHaveLength(1);

    expect(finders.findActivePumpMode(date(30))?.state).toBe("Manual");
    expect(finders.findActiveOverride(date(30))).toBeUndefined();
    expect(finders.findActiveActivities(date(20)).map((s) => s.state)).toEqual(["Walk", "Run"]);
    expect(finders.findActiveProfile(date(20))).toBeUndefined();
    expect(finders.findActiveTempBasal(date(20))).toBeUndefined();
    expect(finders.findActiveBasalDelivery(date(45))?.rate).toBe(0.8);

    expect(finders.findBasalValue(engine.basalData, date(30))?.rate).toBe(0.8);
    expect(finders.findBasalValue([], date(30))).toBeUndefined();
    expect(finders.findSeriesValue(engine.glucoseData, date(4))?.sgv).toBe(105);
    expect(finders.findSeriesValue(engine.glucoseData, date(99))?.sgv).toBe(110);
    expect(finders.findPreviousGlucose(date(12))?.sgv).toBe(110);
    expect(finders.findPreviousGlucose(date(0))).toBeUndefined();
  });

  it("finds the marker nearest the time, the earlier one on a tie", () => {
    const engine = engineFor({
      bolusMarkers: [
        { time: at(18), insulin: 1 },
        { time: at(21), insulin: 2 },
        { time: at(24), insulin: 3 },
      ],
      bgCheckMarkers: [
        { time: at(18), glucose: 100 },
        { time: at(21), glucose: 110 },
      ],
    });
    const { finders } = engine;

    expect(finders.findNearbyBolus(date(20))?.insulin).toBe(2);
    expect(finders.findNearbyBolus(date(22))?.insulin).toBe(2);
    expect(finders.findNearbyBolus(date(22.6))?.insulin).toBe(3);
    expect(finders.findNearbyBolus(date(19.5))?.insulin).toBe(1);
    expect(finders.findNearbyBgCheck(date(19.5))?.glucose).toBe(100);
    expect(finders.findNearbyBgCheck(date(20))?.glucose).toBe(110);
  });

  it("draws the scheduled basal line only where a schedule covers the point, never at a temp's rate", () => {
    const engine = engineFor({
      basalSeries: [
        { timestamp: at(0), rate: 0.8, scheduledRate: 0.8 },
        { timestamp: at(30), rate: 2.0 },
        { timestamp: at(60), rate: 1.2, scheduledRate: 1.2 },
      ],
    });

    expect(engine.scheduledBasalData).toEqual([
      { timestamp: at(0), rate: 0.8 },
      { timestamp: at(30), rate: 0.8 },
      { timestamp: at(30), rate: undefined },
      { timestamp: at(60), rate: 1.2 },
      { timestamp: TO, rate: 1.2 },
    ]);
    expect(engine.hasScheduledBasal).toBe(true);
  });

  it("draws the scheduled basal line across a gap in what is known of the delivery", () => {
    const engine = engineFor({
      basalSeries: [
        { timestamp: at(0), scheduledRate: 0.8, origin: BasalDeliveryOrigin.Unknown },
        { timestamp: at(30), scheduledRate: 1.2, origin: BasalDeliveryOrigin.Unknown },
        { timestamp: at(60), rate: 1.2, scheduledRate: 1.2, origin: BasalDeliveryOrigin.Inferred },
      ],
    });

    expect(engine.scheduledBasalData).toEqual([
      { timestamp: at(0), rate: 0.8 },
      { timestamp: at(30), rate: 1.2 },
      { timestamp: at(60), rate: 1.2 },
      { timestamp: TO, rate: 1.2 },
    ]);
    expect(engine.basalGaps).toHaveLength(2);
  });

  // curveStepAfter draws a step only towards a following point in the same run, so
  // a run of one scheduled point needs the closing point to draw at all.
  it("closes a one-point scheduled run where the schedule ends", () => {
    const engine = engineFor({
      basalSeries: [
        { timestamp: at(0), rate: 2.0 },
        { timestamp: at(30), rate: 0.8, scheduledRate: 0.8 },
        { timestamp: at(60), rate: 2.0 },
      ],
    });

    const run = engine.scheduledBasalData.filter((p) => p.rate != null);
    expect(run).toEqual([
      { timestamp: at(30), rate: 0.8 },
      { timestamp: at(60), rate: 0.8 },
    ]);
  });

  it.each([
    ["the window's end", undefined, TO],
    ["the window's end when now is after it", TO + MINUTE, TO],
    ["now when that is before the window's end", at(45), at(45)],
  ])("holds the last scheduled rate to %s", (_, now, until) => {
    const engine = engineFor(
      { basalSeries: [{ timestamp: at(0), rate: 0.8, scheduledRate: 0.8 }] },
      undefined,
      now
    );

    expect(engine.basalUntil).toBe(until);
    expect(engine.scheduledBasalData).toEqual([
      { timestamp: at(0), rate: 0.8 },
      { timestamp: until, rate: 0.8 },
    ]);
  });

  it("draws no step of the schedule that starts after now", () => {
    const engine = engineFor(
      {
        basalSeries: [
          { timestamp: at(0), rate: 0.8, scheduledRate: 0.8 },
          { timestamp: at(30), rate: 1.2, scheduledRate: 1.2 },
          { timestamp: at(60), rate: 0.5, scheduledRate: 0.5 },
        ],
      },
      undefined,
      at(20)
    );

    expect(engine.basalData.map((p) => p.timestamp)).toEqual([at(0)]);
    expect(engine.scheduledBasalData).toEqual([
      { timestamp: at(0), rate: 0.8 },
      { timestamp: at(20), rate: 0.8 },
    ]);
  });

  it("has no scheduled basal line when no point has a schedule", () => {
    const engine = engineFor({
      basalSeries: [
        { timestamp: at(0), rate: 2.0 },
        { timestamp: at(30), rate: 0.5 },
      ],
    });

    expect(engine.scheduledBasalData.map((p) => p.rate)).toEqual([undefined, undefined]);
    expect(engine.hasScheduledBasal).toBe(false);
  });

  it("marks each stretch with no known rate as a gap, up to the next point or the window's end", () => {
    const engine = engineFor({
      maxBasalRate: 2,
      basalSeries: [
        { timestamp: at(0), rate: 0.8 },
        { timestamp: at(20), origin: BasalDeliveryOrigin.Unknown },
        { timestamp: at(30), rate: 2 },
        { timestamp: at(40), origin: BasalDeliveryOrigin.Unknown },
      ],
    });

    expect(engine.basalGaps).toEqual([
      { start: date(20), end: date(30) },
      { start: date(40), end: new Date(TO) },
    ]);
    expect(engine.finders.findBasalValue(engine.basalData, date(25))?.rate).toBeUndefined();
  });

  it("draws a series with no known rate as one gap, and nothing for a series with no point", () => {
    const pump = engineFor({
      basalSeries: [{ timestamp: at(0), origin: BasalDeliveryOrigin.Unknown }],
    });
    expect(pump.basalGaps).toEqual([{ start: date(0), end: new Date(TO) }]);
    expect(pump.maxBasalRate).toBe(1);

    const without = engineFor({ basalSeries: [] });
    expect([without.basalGaps, without.maxBasalRate]).toEqual([[], 0]);
  });

  it("gives a gap after a suspension a track to be drawn on", () => {
    const engine = engineFor({
      basalSeries: [{ timestamp: at(0), rate: 0 }, { timestamp: at(9) }],
    });

    expect(engine.basalGaps).toHaveLength(1);
    expect(engine.maxBasalRate).toBe(1);
  });

  it("marks basal stale from the last pump sync to the end of the window", () => {
    const lastSync = TO - PUMP_SYNC_STALE_MS - 10 * MINUTE;
    const engine = engineFor({ lastPumpSyncMills: lastSync });

    expect(engine.staleBasalData?.start.getTime()).toBe(lastSync);
    expect(engine.finders.isStaleBasalTime(new Date(TO))).toBe(true);
    expect(engine.finders.isStaleBasalTime(date(10))).toBe(false);
    expect(engineFor({}).finders.isStaleBasalTime(date(10))).toBe(false);
  });

  it("does not mark basal stale while the pump keeps syncing on its scheduled basal", () => {
    const engine = engineFor({
      basalDeliverySpans: [{ startMills: at(0), endMills: at(30), rate: 1 }],
      lastPumpSyncMills: TO - 2 * MINUTE,
    });

    expect(engine.staleBasalData).toBeNull();
  });

  it("judges the basal of a past window at that window's end, not at now", () => {
    const dayLater = TO + 24 * 60 * MINUTE;
    const engine = engineFor({ lastPumpSyncMills: TO - 2 * MINUTE }, undefined, dayLater);

    expect(engine.staleBasalData).toBeNull();
    expect(engine.finders.isStaleBasalTime(new Date(TO))).toBe(false);
  });

  it("reads the pump mode of the latest span when none is active now", () => {
    const engine = engineFor({
      pumpModeSpans: [
        { startMills: at(0), endMills: at(60), state: "Manual" },
        { startMills: at(60), endMills: at(120), state: "Suspended" },
        { startMills: at(120), endMills: at(180), state: "Manual" },
      ],
    });

    expect(engine.currentPumpMode).toBe("Manual");
    expect(engine.uniquePumpModes).toEqual(["Manual", "Suspended"]);
  });

  it("has no pump mode when there is no mode data", () => {
    expect(engineFor({}).currentPumpMode).toBeUndefined();
    expect(engineFor({ lastPumpSyncMills: at(0) }).pumpModeLastKnownMills).toBeNull();
  });

  const OPEN_MODE = [{ startMills: at(-600), state: "Automatic" }];

  it.each([
    ["ten minutes after the last sync", { lastPumpSyncMills: TO - PUMP_SYNC_STALE_MS }, null],
    [
      "longer after the last sync",
      { lastPumpSyncMills: TO - PUMP_SYNC_STALE_MS - MINUTE },
      TO - PUMP_SYNC_STALE_MS - MINUTE,
    ],
    ["with a last sync before the window", { lastPumpSyncMills: at(-300) }, at(-300)],
    ["with no known sync", {}, at(-600)],
    [
      "when the mode is newer than the last sync",
      {
        lastPumpSyncMills: at(-600),
        pumpModeSpans: [{ startMills: TO - MINUTE, state: "Manual" }],
      },
      null,
    ],
    [
      "from its end when it has ended, though the pump syncs",
      {
        lastPumpSyncMills: TO - MINUTE,
        pumpModeSpans: [{ startMills: at(60), endMills: at(70), state: "Suspended" }],
      },
      at(70),
    ],
    [
      "from its end when it has just ended, with no known sync",
      { pumpModeSpans: [{ startMills: at(-600), endMills: TO - 5 * MINUTE, state: "Automatic" }] },
      TO - 5 * MINUTE,
    ],
  ])("dates an old pump mode %s", (_, dto, expected) => {
    const engine = engineFor({ pumpModeSpans: OPEN_MODE, ...dto });
    expect(engine.pumpModeLastKnownMills).toBe(expected);
  });

  it("reads the newest of two open pump modes, in whichever order they come", () => {
    const spans = [
      { startMills: at(-600), state: "Automatic" },
      { startMills: TO - 10 * MINUTE, state: "Suspended" },
    ];
    expect(engineFor({ pumpModeSpans: spans }).currentPumpMode).toBe("Suspended");
    expect(engineFor({ pumpModeSpans: spans.toReversed() }).currentPumpMode).toBe("Suspended");
  });

  it("gives a past window's mode no age", () => {
    const dto = { pumpModeSpans: OPEN_MODE, lastPumpSyncMills: at(0) };
    expect(engineFor(dto).pumpModeLastKnownMills).not.toBeNull();
    expect(engineFor(dto, undefined, TO + 24 * 60 * MINUTE).pumpModeLastKnownMills).toBeNull();
  });

  it("does not read the loop as off once its suspension ended", () => {
    const ended = {
      startMills: at(120),
      endMills: at(180),
      state: "Off",
      category: StateSpanCategory.LoopSuspension,
    };
    expect(engineFor({ pumpModeSpans: [ended] }).currentPumpMode).toBeUndefined();
    expect(
      engineFor({
        pumpModeSpans: [ended, { startMills: at(0), endMills: at(60), state: "Manual" }],
      }).currentPumpMode
    ).toBe("Manual");
  });

  it("keeps tracker markers inside the window, in time order", () => {
    const engine = engineFor({
      trackerMarkers: [{ time: at(90) }, { time: at(30) }, { time: at(-30) }],
    });
    expect(engine.displayTrackerMarkers.map((m) => m.time.getTime())).toEqual([at(30), at(90)]);
  });
});

describe("createChartDataView onSettled", () => {
  function read() {
    const range = { from: new Date(FROM), to: new Date(TO) };
    const source = $state<{ data: TransformedChartData | null; error: string | null }>({
      data: null,
      error: null,
    });
    const onSettled = vi.fn();
    roots.push(
      $effect.root(() => {
        createChartDataView(
          {
            get serverChartData() {
              return source.data;
            },
            glucoseData: [],
            predictionData: null,
            predictionError: null,
            get chartDataError() {
              return source.error;
            },
            predictionAvailability: "unavailable",
            effectiveShowPredictions: false,
            nowMinute: TO,
            lookbackHours: 6,
            fullDataRange: range,
            displayDateRange: range,
            displayDateRangeWithPredictions: range,
            fullXDomain: range,
          },
          onSettled
        );
      })
    );
    flushSync();
    return { source, onSettled };
  }

  const answer = () => transformChartData({ maxBasalRate: 0, maxIob: 0, minIob: 0, maxCob: 0 });

  it("waits while the read is pending", () => {
    expect(read().onSettled).not.toHaveBeenCalled();
  });

  it("fires once when the read fails, and not again for data that follows", () => {
    const { source, onSettled } = read();

    source.error = "offline";
    flushSync();
    expect(onSettled).toHaveBeenCalledTimes(1);
    source.error = null;
    source.data = answer();
    flushSync();

    expect(onSettled).toHaveBeenCalledTimes(1);
  });

  it("fires once for data, and not again when the data changes", () => {
    const { source, onSettled } = read();

    source.data = answer();
    flushSync();
    source.data = answer();
    flushSync();

    expect(onSettled).toHaveBeenCalledTimes(1);
  });

  it("fires once when data and an error arrive together", () => {
    const { source, onSettled } = read();

    source.data = answer();
    source.error = "offline";
    flushSync();

    expect(onSettled).toHaveBeenCalledTimes(1);
  });
});
