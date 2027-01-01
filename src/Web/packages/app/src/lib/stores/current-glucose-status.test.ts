import { afterEach, describe, it, expect, vi, beforeEach } from "vitest";
import { GlucoseStatus } from "@nocturne/api-client";
import {
  currentGlucoseChange,
  currentGlucoseStatus,
  isShownReadingStale,
} from "./current-glucose-status.svelte";
import { sensorGlucoseToEntry } from "./realtime-store.svelte";
import { readServerClock } from "./server-clock.svelte";

const summary = vi.hoisted(() => ({
  current: undefined as
    | {
        current?: { mills: number; sgv: number; status?: GlucoseStatus; delta?: number };
        staleAfterMills?: number;
      }
    | undefined,
}));

vi.mock("#lib/api/generated/summaries.generated.remote.js", () => ({
  getSummary: () => summary,
}));

describe("currentGlucoseStatus", () => {
  beforeEach(() => {
    summary.current = undefined;
  });

  it("is the server status when the summary describes the newest reading", () => {
    summary.current = { current: { mills: 1000, sgv: 120, status: GlucoseStatus.High } };

    expect(currentGlucoseStatus({ mills: 1000, sgv: 120 })).toBe(GlucoseStatus.High);
  });

  it("is undefined while the summary still describes an earlier reading", () => {
    summary.current = { current: { mills: 1000, sgv: 120, status: GlucoseStatus.High } };

    expect(currentGlucoseStatus({ mills: 2000, sgv: 120 })).toBeUndefined();
  });

  it("is undefined before the summary has loaded or with no reading", () => {
    expect(currentGlucoseStatus({ mills: 1000, sgv: 120 })).toBeUndefined();
    expect(currentGlucoseStatus(undefined)).toBeUndefined();
  });
});

describe("currentGlucoseChange", () => {
  beforeEach(() => {
    summary.current = undefined;
  });

  it.each([7, 0, -3])("is the server's change of %d for the reading it describes", (delta) => {
    summary.current = { current: { mills: 1000, sgv: 120, delta } };

    expect(currentGlucoseChange({ mills: 1000, sgv: 120 })).toBe(delta);
  });

  it("is null while the summary still describes an earlier reading", () => {
    summary.current = { current: { mills: 1000, sgv: 120, delta: 7 } };

    expect(currentGlucoseChange({ mills: 2000, sgv: 120 })).toBeNull();
  });

  it("is null, not 0, when the server serves no change", () => {
    summary.current = { current: { mills: 1000, sgv: 120 } };

    expect(currentGlucoseChange({ mills: 1000, sgv: 120 })).toBeNull();
  });

  it("is null before the summary has loaded or with no reading", () => {
    expect(currentGlucoseChange({ mills: 1000, sgv: 120 })).toBeNull();
    expect(currentGlucoseChange(undefined)).toBeNull();
  });
});

describe("the reading the summary describes", () => {
  beforeEach(() => {
    summary.current = {
      current: { mills: 1000, sgv: 118.4, status: GlucoseStatus.High, delta: 7 },
    };
  });

  it.each([
    ["a live entry", { mills: 1000, sgv: 118.4, mgdl: 118.4 }],
    ["an entry with mgdl only", { mills: 1000, mgdl: 118.4 }],
    ["a reading of the first load", sensorGlucoseToEntry({ mills: 1000, mgdl: 118.4 })],
  ])("is matched by %s, fraction and all", (_name, reading) => {
    expect(currentGlucoseStatus(reading)).toBe(GlucoseStatus.High);
    expect(currentGlucoseChange(reading)).toBe(7);
  });

  it("is not a corrected value at the same time", () => {
    const corrected = { mills: 1000, sgv: 150 };

    expect(currentGlucoseStatus(corrected)).toBeUndefined();
    expect(currentGlucoseChange(corrected)).toBeNull();
  });
});

describe("isShownReadingStale", () => {
  const MINUTE = 60_000;
  const NOW = 1_000 * MINUTE;
  const shown = (mills: number | undefined, status?: GlucoseStatus) => ({ mills, status });
  const store = { currentEntry: { mills: NOW }, now: NOW };

  beforeEach(() => {
    summary.current = undefined;
  });

  it.each([
    [0, false],
    [11 * MINUTE, false],
    [12 * MINUTE, false],
    [12 * MINUTE + 1, true],
    [25 * MINUTE, true],
  ])("before the server has answered, a reading %d ms old is stale: %s", (age, stale) => {
    expect(isShownReadingStale(store, shown(NOW - age))).toBe(stale);
  });

  it.each([
    [20 * MINUTE, false],
    [20 * MINUTE + 1, true],
  ])("follows the age the server serves: %d ms old is stale: %s", (age, stale) => {
    summary.current = { staleAfterMills: 20 * MINUTE };

    expect(isShownReadingStale(store, shown(NOW - age))).toBe(stale);
  });

  describe("on a device whose clock is wrong", () => {
    const serverAhead = (ms: number) => {
      const asked = Date.now();
      readServerClock(asked + ms, asked);
    };
    /** A reading `ageMs` old by the server's clock, which is `ahead` of the device's. */
    const agedByServer = (ageMs: number, ahead: number) => shown(NOW + ahead - ageMs);

    afterEach(() => serverAhead(0));

    it.each([
      ["10 minutes slow", 10 * MINUTE],
      ["15 minutes fast", -15 * MINUTE],
    ])("follows the server's clock: %s", (_name, ahead) => {
      serverAhead(ahead);

      expect(isShownReadingStale(store, agedByServer(MINUTE, ahead))).toBe(false);
      expect(isShownReadingStale(store, agedByServer(12 * MINUTE, ahead))).toBe(false);
      expect(isShownReadingStale(store, agedByServer(20 * MINUTE, ahead))).toBe(true);
    });
  });

  it("is stale when the server says so, whatever its age", () => {
    expect(isShownReadingStale(store, shown(NOW, GlucoseStatus.Stale))).toBe(true);
  });

  it("is not stale with no reading", () => {
    expect(isShownReadingStale({ currentEntry: null, now: NOW }, shown(undefined))).toBe(false);
  });

  it("is stale with a reading that carries no time", () => {
    expect(isShownReadingStale({ currentEntry: {}, now: NOW }, shown(undefined))).toBe(true);
  });

  it("is stale with no store", () => {
    expect(isShownReadingStale(null, shown(NOW))).toBe(true);
  });
});
