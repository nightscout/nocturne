import { describe, expect, it } from "vitest";
import { GlucoseStatus, SensorRangeSide } from "@nocturne/api-client";
import { uploaderBattery } from "#lib/components/dashboard/uploader-battery.js";
import {
  glucoseFieldText,
  readingAge,
  type GlucoseFieldState,
} from "./glucose-field-text.svelte.js";
import { time } from "./formatting.js";

const MINUTE = 60_000;
const now = Date.UTC(2026, 5, 14, 9, 30);

const state = (
  glucose: Partial<GlucoseFieldState["glucose"]> = {},
  rest: Partial<Omit<GlucoseFieldState, "glucose">> = {}
): GlucoseFieldState => ({
  glucose: {
    value: 112,
    mills: now - 2 * MINUTE,
    status: GlucoseStatus.InRange,
    direction: "FortyFiveUp",
    bgDelta: 7,
    outsideSensorRange: undefined,
    readFailed: false,
    readRefused: false,
    ...glucose,
  },
  units: "mg/dl",
  loading: false,
  stale: false,
  disconnected: false,
  now,
  battery: null,
  ...rest,
});

const battery = (level: number, status: string, isCharging = false) =>
  uploaderBattery({
    level,
    status,
    devices: { uploader: {} },
    min: { battery: level, isCharging },
  });

describe("glucoseFieldText", () => {
  it.each([
    [GlucoseStatus.UrgentLow, "very-low", "Very low"],
    [GlucoseStatus.Low, "low", "Low"],
    [GlucoseStatus.InRange, "in-range", "In range"],
    [GlucoseStatus.High, "high", "High"],
    [GlucoseStatus.UrgentHigh, "very-high", "Very high"],
  ])("takes the range of %s from the server, whatever the value", (status, tone, word) => {
    const text = glucoseFieldText(state({ status }));

    expect(text).toMatchObject({ tone, word, value: "112", unit: "mg/dL" });
    expect(text.name).toBe(`Current glucose: 112 mg/dL, ${word}, rising slowly, +7, 2 min ago`);
  });

  it.each([undefined, GlucoseStatus.Unknown])(
    "is neutral with no range word while the status is %s",
    (status) => {
      expect(glucoseFieldText(state({ status }))).toMatchObject({
        tone: "unset",
        word: "Range not known",
        value: "112",
      });
    }
  );

  it.each([
    ["the page's limit", {}, { stale: true }],
    ["the server's status", { status: GlucoseStatus.Stale }, {}],
  ])("drops the trend of a reading that is old by %s", (_, glucose, rest) => {
    const mills = now - 26 * MINUTE;
    const text = glucoseFieldText(state({ mills, ...glucose }, rest));

    expect(text).toMatchObject({
      tone: "old",
      word: "Old reading",
      value: "112",
      direction: null,
      detail: "",
      age: `26 min ago, at ${time(mills)}`,
    });
    expect(text.name).not.toMatch(/rising|\+7|In range/);
  });

  it("names the day of a reading older than a day", () => {
    const text = glucoseFieldText(state({ mills: now - 50 * 60 * MINUTE }, { stale: true }));
    expect(text.age).toMatch(/Jun 12, 2026/);
  });

  it.each([
    [{}, "No reading", "Nothing in the last 24 hours"],
    [{ mills: now }, "No reading", ""],
    [{ readFailed: true }, "Glucose could not be loaded", ""],
    [{ readRefused: true, readFailed: true }, "Glucose is not shared", ""],
  ])("shows a dash and the reason, never a number: %o", (glucose, word, detail) => {
    const text = glucoseFieldText(
      state(
        { value: null, mills: undefined, status: undefined, ...glucose },
        { battery: battery(35, "ok") }
      )
    );

    expect(text).toMatchObject({
      tone: "none",
      value: "–",
      unit: null,
      direction: null,
      word,
      detail,
      age: "",
      battery: null,
    });
    expect(text.name).toBe(`Current glucose: ${[word, detail].filter(Boolean).join(", ")}`);
  });

  it("loads only while there is no value", () => {
    const empty = { value: null, mills: undefined, status: undefined };
    expect(glucoseFieldText(state(empty, { loading: true }))).toMatchObject({
      loading: true,
      name: "Current glucose: Loading",
    });
    expect(glucoseFieldText(state({}, { loading: true })).loading).toBe(false);
  });

  it.each([
    [SensorRangeSide.Below, 39, "LOW", "Below the sensor range", "Below the range of the sensor"],
    [SensorRangeSide.Above, 401, "HIGH", "Above the sensor range", "Above the range of the sensor"],
  ])(
    "shows a reading %s the sensor's range as the word, with no number, unit or change",
    (outsideSensorRange, value, word, detail, spoken) => {
      const text = glucoseFieldText(state({ outsideSensorRange, value }));

      expect(text).toMatchObject({
        value: word,
        unit: null,
        word: "In range",
        detail,
        shortDetail: "Sensor limit",
        direction: "FortyFiveUp",
      });
      expect(text.name).toContain(`${spoken}, In range`);
      expect(text.name).not.toContain(String(value));
    }
  );

  it("shows no flat arrow past the sensor's range", () => {
    const text = glucoseFieldText(
      state({ outsideSensorRange: SensorRangeSide.Above, direction: "Flat" })
    );
    expect(text.direction).toBeNull();
    expect(text.name).not.toContain("stable");
  });

  it.each(["", "NONE", "NOT COMPUTABLE"])("says that the trend %o is unknown", (direction) => {
    expect(glucoseFieldText(state({ direction })).detail).toBe("trend unknown, +7");
  });

  it("leaves out a change the server does not give", () => {
    expect(glucoseFieldText(state({ bgDelta: null })).detail).toBe("rising slowly");
  });

  it("writes the value and the change in the reader's units", () => {
    expect(glucoseFieldText(state({ value: 256 }, { units: "mmol" }))).toMatchObject({
      value: "14.2",
      unit: "mmol/L",
      detail: "rising slowly, +0.4",
    });
  });

  it("keeps the range of a current reading while there is no connection, and says so", () => {
    const text = glucoseFieldText(state({}, { disconnected: true }));
    expect(text).toMatchObject({ tone: "in-range", word: "In range", disconnected: true });
    expect(text.name).toMatch(/No connection$/);
  });

  it.each([
    ["ok", false],
    ["warn", true],
    ["urgent", true],
  ])("marks the battery low by the server's status %s", (status, low) => {
    const text = glucoseFieldText(state({}, { battery: battery(35, status) }));
    expect(text.battery).toMatchObject({ text: "35%", low });
    expect(text.name).toMatch(/Uploader battery 35%$/);
  });
});

describe("readingAge", () => {
  it.each([
    [0.5, "now"],
    [-3, "now"],
    [1, "1 min ago"],
    [59, "59 min ago"],
    [60, "1 h ago"],
    [86, "1 h 26 min ago"],
    [23 * 60 + 59, "23 h 59 min ago"],
    [24 * 60, "yesterday"],
  ])("words %d minutes", (minutes, words) => {
    expect(readingAge(now - minutes * MINUTE, now)).toBe(words);
  });
});

describe("uploaderBattery", () => {
  it("is null when no uploader reports one", () => {
    expect(uploaderBattery(undefined)).toBeNull();
    expect(uploaderBattery({ devices: {}, min: { battery: 50 } })).toBeNull();
    expect(uploaderBattery({ devices: { uploader: {} } })).toBeNull();
  });
});
