import { describe, it, expect } from "vitest";
import type { Entry } from "#lib/websocket/types.js";
import { GlucoseStatus, SensorRangeSide } from "@nocturne/api-client";
import { clockGlucoseSourceOf } from "./realtime-store.svelte";

const MILLS = Date.UTC(2026, 11, 31, 14, 5);

type ClockSourceStore = Parameters<typeof clockGlucoseSourceOf>[0];

/**
 * The store's own `currentBG` carries 0 for the dashboard, so a source built over it could not tell
 * an absent reading from a real one. This stands in the entries it is derived from instead.
 */
function storeWith(entries: Entry[]): ClockSourceStore {
  const sorted = [...entries].sort((a, b) => (b.mills || 0) - (a.mills || 0));
  return {
    currentEntry: sorted[0] ?? null,
    direction: sorted[0]?.direction ?? "",
    demoMode: false,
  };
}

describe("clockGlucoseSourceOf server reads", () => {
  it("asks for the range and change of the newest reading", () => {
    const store = storeWith([{ mills: MILLS, sgv: 120 } as Entry]);
    const asked: (Entry | null)[] = [];
    const source = clockGlucoseSourceOf(store, {
      statusOf: (reading) => {
        asked.push(reading);
        return GlucoseStatus.High;
      },
      changeOf: (reading) => {
        asked.push(reading);
        return 7;
      },
    });

    expect(source.status).toBe(GlucoseStatus.High);
    expect(source.bgDelta).toBe(7);
    expect(asked).toEqual([store.currentEntry, store.currentEntry]);
  });

  it("has no status and no change when nothing gives one", () => {
    const source = clockGlucoseSourceOf(storeWith([]));

    expect(source.status).toBeUndefined();
    expect(source.bgDelta).toBeNull();
  });
});

describe("clockGlucoseSourceOf", () => {
  it("has no reading, age or delta when the store holds no entries", () => {
    const source = clockGlucoseSourceOf(storeWith([]));

    expect(source.currentBG).toBeNull();
    expect(source.lastUpdated).toBeNull();
    expect(source.bgDelta).toBeNull();
  });

  it("reads the newest entry's value and time", () => {
    const source = clockGlucoseSourceOf(
      storeWith([
        { sgv: 120, mills: MILLS, direction: "Flat" },
        { sgv: 200, mills: MILLS - 60 * 60_000 },
      ])
    );

    expect(source.currentBG).toBe(120);
    expect(source.lastUpdated).toBe(MILLS);
    expect(source.direction).toBe("Flat");
  });

  it("falls back to mgdl on an entry carrying no sgv", () => {
    const source = clockGlucoseSourceOf(storeWith([{ mgdl: 88, mills: MILLS }]));

    expect(source.currentBG).toBe(88);
  });

  it("has no value, direction or range for a newest reading without a value", () => {
    const newest = { sgv: 0, mills: MILLS, direction: "Flat" };
    const source = clockGlucoseSourceOf(
      storeWith([newest, { sgv: 110, mills: MILLS - 5 * 60_000 }]),
      { statusOf: () => GlucoseStatus.UrgentLow, changeOf: () => null }
    );

    expect(source.currentBG).toBeNull();
    expect(source.direction).toBe("");
    expect(source.status).toBeUndefined();
    expect(source.lastUpdated).toBe(MILLS);
  });

  it("works out no change of its own from the readings it holds", () => {
    const source = clockGlucoseSourceOf(
      storeWith([
        { sgv: 120, mills: MILLS, delta: 4 },
        { sgv: 113, mills: MILLS - 5 * 60_000 },
      ])
    );

    expect(source.bgDelta).toBeNull();
  });

  it("follows the store rather than sampling it once", () => {
    const store = storeWith([]);
    const source = clockGlucoseSourceOf(store);

    expect(source.currentBG).toBeNull();

    Object.assign(store, {
      currentEntry: { sgv: 99, mills: MILLS },
    });

    expect(source.currentBG).toBe(99);
  });

  it("says which side of the sensor's range the newest reading was past", () => {
    const entry = { mills: MILLS, sgv: 401, outsideSensorRange: "Above" } as Entry;

    expect(clockGlucoseSourceOf(storeWith([entry])).outsideSensorRange).toBe(SensorRangeSide.Above);
    expect(
      clockGlucoseSourceOf(storeWith([{ mills: MILLS, sgv: 401 } as Entry])).outsideSensorRange
    ).toBeUndefined();
  });
});
