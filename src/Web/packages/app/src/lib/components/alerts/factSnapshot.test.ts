import { afterEach, describe, expect, it } from "vitest";
import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
import { FactSnapshotLog, leafFactBinding, leafFactText } from "./factSnapshot";
import { summarizeCondition } from "./summarizeCondition.svelte";
import { TempBasalMetric, type ConditionNode } from "./types";

const rateLeaf = (rate: number): ConditionNode => ({
  type: "rate_of_change",
  rate_of_change: { operator: "<=", value: -rate },
});

describe("leafFactBinding rate_of_change", () => {
  afterEach(() => {
    glucoseUnits.current = "mg/dl";
  });

  it.each(["mg/dl", "mmol"] as const)(
    "shows 1.5 mg/dL per minute as the rule summary does in %s",
    (units) => {
      glucoseUnits.current = units;
      const shown = leafFactBinding(rateLeaf(1.5))!.format(1.5);
      expect(summarizeCondition(rateLeaf(1.5))).toBe(`Glucose falling at least ${shown}`);
    }
  );

  it("shows the rate in the display unit", () => {
    const format = leafFactBinding(rateLeaf(1.5))!.format;
    glucoseUnits.current = "mg/dl";
    expect(format(1.5)).toBe("1.5 mg/dL per minute");
    glucoseUnits.current = "mmol";
    expect(format(1.5)).toBe("0.08 mmol/L per minute");
  });
});

describe("leafFactText reservoir", () => {
  const leaf: ConditionNode = {
    type: "reservoir",
    reservoir: { operator: "<=", value: 20 },
  };
  const log = (bound: number | undefined) =>
    new FactSnapshotLog({
      reservoir: [{ atMs: 0, value: 18 }],
      reservoir_is_upper_bound: bound === undefined ? [] : [{ atMs: 0, value: bound }],
    });

  it("shows an upper bound as at most the estimate", () => {
    expect(leafFactText(leaf, log(1), 10)).toBe("≤ 18 U (estimate)");
  });

  it.each([0, undefined])("shows an exact reservoir plainly when the bound is %s", (bound) => {
    expect(leafFactText(leaf, log(bound), 10)).toBe("18.0 U");
  });

  it("shows nothing before the first reading", () => {
    expect(leafFactText(leaf, log(1), -1)).toBeNull();
  });
});

describe("leafFactText", () => {
  const log = new FactSnapshotLog(
    Object.fromEntries(
      Object.entries({
        iob: 1.25,
        cob: 30,
        time_since_last_carb_minutes: 200,
        time_since_last_bolus_minutes: 45,
        pump_battery_percent: 80,
        uploader_battery_percent: 35,
        loop_stale_minutes: 4,
        loop_enaction_stale_minutes: 25,
        temp_basal_rate: 0.45,
      }).map(([key, value]) => [key, [{ atMs: 0, value }]])
    )
  );

  it.each<[string, ConditionNode]>([
    ["1.25 U", { type: "iob" }],
    ["30.0 g", { type: "cob" }],
    ["3h 20m", { type: "time_since_last_carb" }],
    ["45m", { type: "time_since_last_bolus" }],
    ["80%", { type: "pump_battery" }],
    ["35%", { type: "uploader_battery" }],
    ["4m", { type: "loop_stale" }],
    ["25m", { type: "loop_enaction_stale" }],
    [
      "0.45 U/h",
      { type: "temp_basal", temp_basal: { metric: TempBasalMetric.Rate, operator: ">", value: 1 } },
    ],
  ])("shows %s to the condition on that fact, and to no other", (text, node) => {
    expect(leafFactText(node, log, 0)).toBe(text);
  });
});

describe("leafFactText threshold", () => {
  const leaf: ConditionNode = {
    type: "threshold",
    threshold: { operator: "<", value: 70 },
  };
  const log = new FactSnapshotLog({
    latest_glucose: [
      { atMs: 0, value: 39 },
      { atMs: 10, value: 100 },
      { atMs: 20, value: 401 },
    ],
    latest_glucose_is_below_sensor_range: [
      { atMs: 0, value: 1 },
      { atMs: 10, value: 0 },
    ],
    latest_glucose_is_above_sensor_range: [
      { atMs: 0, value: 0 },
      { atMs: 20, value: 1 },
    ],
  });

  it.each([
    [5, "LOW"],
    [15, "100 mg/dL"],
    [25, "HIGH"],
  ])("at %d reads %s", (atMs, text) => {
    expect(leafFactText(leaf, log, atMs)).toBe(text);
  });
});

describe("leafFactBinding unit suffixes", () => {
  const format = (type: ConditionNode["type"]) =>
    leafFactBinding({ type } as ConditionNode)!.format;

  it("writes each unit after the value", () => {
    expect(format("iob")(1.234)).toBe("1.23 U");
    expect(format("cob")(12.34)).toBe("12.3 g");
    expect(format("sensor_age")(2.26)).toBe("2.3d");
    expect(format("site_age")(5)).toBe("5.0h");
  });

  it("shows hours of a day or more as days", () => {
    expect(format("site_age")(36)).toBe("1.5d");
  });

  it("shows transmitter days as whole days", () => {
    const transmitter = (metric: string) =>
      leafFactBinding({
        type: "transmitter_battery",
        transmitter_battery: { metric, operator: "<", value: 10 },
      } as ConditionNode)!;
    expect(transmitter("days").format(45.4)).toBe("45d");
    expect(transmitter("days").factKey).toBe("transmitter_days");
    expect(transmitter("voltage_a").format(45.4)).toBe("45");
  });
});
