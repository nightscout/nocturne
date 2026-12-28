import { describe, it, expect } from "vitest";
import { AlertComparisonOperator } from "@nocturne/api-client";
import {
  AlertLimitFact,
  AlertWeekday,
  AlertWindowExtreme,
  defaultPayload,
  ForecastCurve,
  GlucoseBucket,
  PumpModeState,
  SensorState,
  StateSpanCategory,
  TempBasalMetric,
  TransmitterBatteryMetric,
  type ConditionNode,
  type PredictedCondition,
} from "./types";
import { alertWeekdayLabel, summarizeCondition } from "./summarizeCondition.svelte";
import { LEAF_FACTS } from "./factCatalog";
import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";

describe("summarizeCondition", () => {
  it("returns a non-empty string for every fact-catalog leaf kind", () => {
    // Regression guard: every leaf the editor can create must render something
    // in the rule sidebar. Returning undefined would render as the literal
    // string "undefined" in the sidebar disclosure body.
    for (const fact of LEAF_FACTS) {
      const node = defaultPayload(fact.kind);
      const summary = summarizeCondition(node);
      expect(summary, `summarizeCondition for kind=${fact.kind}`).toBeTruthy();
    }
  });

  it("names the forecast curve a predicted condition reads, and none for the default", () => {
    glucoseUnits.current = "mg/dl";
    const forecast = (choice: Partial<PredictedCondition>): ConditionNode => ({
      type: "predicted",
      predicted: { operator: "<", value: 70, within_minutes: 30, ...choice },
    });
    expect(summarizeCondition(forecast({}))).toBe("Predicted glucose < 70 mg/dL in 30 minutes");
    expect(summarizeCondition(forecast({ curve: ForecastCurve.Cob }))).toBe(
      "COB forecast < 70 mg/dL in 30 minutes"
    );
    expect(summarizeCondition(forecast({ min_of: [ForecastCurve.Iob, ForecastCurve.Zt] }))).toBe(
      "Lowest of IOB forecast and Zero temp forecast < 70 mg/dL in 30 minutes"
    );
    expect(summarizeCondition(forecast({ max_of: [ForecastCurve.Uam] }))).toBe(
      "Highest of UAM forecast < 70 mg/dL in 30 minutes"
    );
  });

  it("summarizes the loop's eventual glucose and the carbs it needs", () => {
    glucoseUnits.current = "mg/dl";
    expect(
      summarizeCondition({
        type: "eventual_glucose",
        eventual_glucose: { operator: "<", value: 80, clear_margin: 5 },
      })
    ).toBe("Eventual glucose < 80 mg/dL, clear margin 5 mg/dL");
    expect(
      summarizeCondition({ type: "carbs_required", carbs_required: { operator: ">=", value: 10 } })
    ).toBe("Carbs needed ≥ 10 g");
  });

  it("summarizes the conditions on a time window of readings", () => {
    glucoseUnits.current = "mg/dl";
    expect(
      summarizeCondition({
        type: "glucose_change",
        glucose_change: { operator: "<=", value: -30, window_minutes: 15, clear_margin: 5 },
      })
    ).toBe("Glucose change in 15 minutes ≤ -30 mg/dL, clear margin 5 mg/dL");
    expect(
      summarizeCondition({
        type: "glucose_change",
        glucose_change: { operator: ">=", value: 40, window_minutes: 30 },
      })
    ).toBe("Glucose change in 30 minutes ≥ +40 mg/dL");
    expect(
      summarizeCondition({
        type: "glucose_extreme",
        glucose_extreme: {
          of: AlertWindowExtreme.Min,
          operator: "<",
          value: 70,
          window_minutes: 60,
        },
      })
    ).toBe("Lowest glucose in 1 hour < 70 mg/dL");
    expect(
      summarizeCondition({
        type: "glucose_extreme",
        glucose_extreme: {
          of: AlertWindowExtreme.Max,
          operator: ">",
          value: 250,
          window_minutes: 120,
          clear_margin: 10,
        },
      })
    ).toBe("Highest glucose in 2 hours > 250 mg/dL, clear margin 10 mg/dL");
    expect(
      summarizeCondition({
        type: "glucose_count",
        glucose_count: {
          reading: { operator: "<", value: 70 },
          window_minutes: 60,
          count: { operator: ">=", value: 3 },
        },
      })
    ).toBe("Number of readings < 70 mg/dL in 1 hour ≥ 3");
    expect(
      summarizeCondition({
        type: "glucose_count",
        glucose_count: {
          reading: { operator: ">", value: 180 },
          window_minutes: 180,
          percent: { operator: ">", value: 50 },
        },
      })
    ).toBe("Percent of readings > 180 mg/dL in 3 hours > 50%");
  });

  it("says a glucose change in the display unit, with its sign", () => {
    glucoseUnits.current = "mmol";
    expect(
      summarizeCondition({
        type: "glucose_change",
        glucose_change: { operator: "<=", value: -36, window_minutes: 20 },
      })
    ).toBe("Glucose change in 20 minutes ≤ -2.0 mmol/L");
    glucoseUnits.current = "mg/dl";
  });

  it("says a limit from a fact in words, with its offset", () => {
    glucoseUnits.current = "mg/dl";
    expect(
      summarizeCondition({
        type: "threshold",
        threshold: { operator: "<", value_from: { fact: AlertLimitFact.TargetLow, offset: -10 } },
      })
    ).toBe("Glucose below target low minus 10 mg/dL");
    expect(
      summarizeCondition({
        type: "predicted",
        predicted: {
          operator: "<",
          within_minutes: 30,
          value_from: { fact: AlertLimitFact.LatestGlucose, offset: -30 },
        },
      })
    ).toBe("Predicted glucose < latest glucose minus 30 mg/dL in 30 minutes");
    expect(
      summarizeCondition({
        type: "eventual_glucose",
        eventual_glucose: {
          operator: ">",
          value_from: { fact: AlertLimitFact.TargetHigh, offset: 20 },
        },
      })
    ).toBe("Eventual glucose > target high plus 20 mg/dL");
    expect(
      summarizeCondition({
        type: "threshold",
        threshold: {
          operator: ">",
          value_from: { fact: AlertLimitFact.TargetHigh },
          clear_margin: 5,
        },
      })
    ).toBe("Glucose above target high, clear margin 5 mg/dL");
  });

  it("says a limit offset in mmol/L when that is the display unit", () => {
    glucoseUnits.current = "mmol";
    expect(
      summarizeCondition({
        type: "threshold",
        threshold: { operator: "<", value_from: { fact: AlertLimitFact.TargetLow, offset: -18 } },
      })
    ).toBe("Glucose below target low minus 1.0 mmol/L");
    glucoseUnits.current = "mg/dl";
  });

  it("names the transmitter reading a rule compares", () => {
    const reading = (
      metric: TransmitterBatteryMetric,
      operator: string,
      value: number
    ): ConditionNode => ({
      type: "transmitter_battery",
      transmitter_battery: { metric, operator, value },
    });
    expect(summarizeCondition(reading(TransmitterBatteryMetric.VoltageA, "<", 290))).toBe(
      "Transmitter voltage A < 290"
    );
    expect(summarizeCondition(reading(TransmitterBatteryMetric.Resistance, ">=", 1400))).toBe(
      "Transmitter resistance ≥ 1400"
    );
  });

  it("says a clear margin above 0 and leaves out a margin of 0", () => {
    glucoseUnits.current = "mg/dl";
    const low = (clear_margin?: number): ConditionNode => ({
      type: "threshold",
      threshold: { operator: "<", value: 70, clear_margin },
    });
    expect(summarizeCondition(low(5))).toBe("Glucose below 70 mg/dL, clear margin 5 mg/dL");
    expect(summarizeCondition(low(0))).toBe("Glucose below 70 mg/dL");
    expect(summarizeCondition(low())).toBe("Glucose below 70 mg/dL");
    expect(
      summarizeCondition({ type: "iob", iob: { operator: ">", value: 2, clear_margin: 0.5 } })
    ).toBe("Insulin on board > 2 U, clear margin 0.5 U");
  });

  it("says a rate margin with its fraction", () => {
    glucoseUnits.current = "mg/dl";
    expect(
      summarizeCondition({
        type: "rate_of_change",
        rate_of_change: { operator: "<=", value: -2, clear_margin: 0.4 },
      })
    ).toBe("Glucose falling at least 2 mg/dL per minute, clear margin 0.4 mg/dL per minute");
  });

  it("says a rate with its fraction in mg/dL", () => {
    glucoseUnits.current = "mg/dl";
    expect(
      summarizeCondition({
        type: "rate_of_change",
        rate_of_change: { operator: "<=", value: -1.5 },
      })
    ).toBe("Glucose falling at least 1.5 mg/dL per minute");
  });

  it("says a rate and its margin with their fraction in mmol/L", () => {
    glucoseUnits.current = "mmol";
    try {
      expect(
        summarizeCondition({
          type: "rate_of_change",
          rate_of_change: { operator: "<=", value: -1.5, clear_margin: 0.5 },
        })
      ).toBe(
        "Glucose falling at least 0.08 mmol/L per minute, clear margin 0.03 mmol/L per minute"
      );
    } finally {
      glucoseUnits.current = "mg/dl";
    }
  });

  it("says a glucose margin in the display unit", () => {
    glucoseUnits.current = "mmol";
    try {
      const summary = summarizeCondition({
        type: "threshold",
        threshold: { operator: "<", value: 72, clear_margin: 18 },
      });
      expect(summary).toBe("Glucose below 4.0 mmol/L, clear margin 1.0 mmol/L");
    } finally {
      glucoseUnits.current = "mg/dl";
    }
  });

  it("renders day-of-week days by name", () => {
    const node: ConditionNode = {
      type: "day_of_week",
      day_of_week: { days: [AlertWeekday.Saturday, AlertWeekday.Sunday] },
    };
    expect(summarizeCondition(node)).toBe("On Sat or Sun");
  });

  it("starts every leaf chip with an uppercase letter", () => {
    for (const fact of LEAF_FACTS) {
      const summary = summarizeCondition(defaultPayload(fact.kind));
      expect(summary, `kind=${fact.kind}`).toMatch(/^\p{Lu}/u);
    }
  });

  it("renders every pump mode as one sentence-case phrase, active and not", () => {
    for (const mode of Object.values(PumpModeState)) {
      for (const isActive of [true, false]) {
        const chip = summarizeCondition({
          type: "pump_state",
          pump_state: { mode, is_active: isActive },
        });
        expect(chip, `mode=${mode} active=${isActive}`).toMatch(
          /^Pump (not )?(in (automatic|manual|sleep|exercise) mode|in Liberty mode|limited|boosting|easing off|suspended|off)$/
        );
      }
    }
  });

  it("keeps pump mode names lowercase except the named Liberty mode", () => {
    const chip = (mode: PumpModeState): string =>
      summarizeCondition({ type: "pump_state", pump_state: { mode, is_active: true } });
    expect(chip(PumpModeState.Automatic)).toBe("Pump in automatic mode");
    expect(chip(PumpModeState.Manual)).toBe("Pump in manual mode");
    expect(chip(PumpModeState.Sleep)).toBe("Pump in sleep mode");
    expect(chip(PumpModeState.Exercise)).toBe("Pump in exercise mode");
    expect(chip(PumpModeState.Liberty)).toBe("Pump in Liberty mode");
  });

  it("renders a boosting pump and its negation", () => {
    const boosting = (isActive: boolean): ConditionNode => ({
      type: "pump_state",
      pump_state: { mode: PumpModeState.Boost, is_active: isActive },
    });
    expect(summarizeCondition(boosting(true))).toBe("Pump boosting");
    expect(summarizeCondition(boosting(false))).toBe("Pump not boosting");
  });

  it("adds the duration to a pump mode", () => {
    const node: ConditionNode = {
      type: "pump_state",
      pump_state: { mode: PumpModeState.Boost, is_active: true, for_minutes: 90 },
    };
    expect(summarizeCondition(node)).toBe("Pump boosting for 90 minutes");
  });

  it("renders a rate of change by its operator and signed value", () => {
    const chip = (operator: string, value: number): ConditionNode => ({
      type: "rate_of_change",
      rate_of_change: { operator, value },
    });
    expect(summarizeCondition(chip("<=", -3))).toBe("Glucose falling at least 3 mg/dL per minute");
    expect(summarizeCondition(chip("<", -3))).toBe("Glucose falling more than 3 mg/dL per minute");
    expect(summarizeCondition(chip(">=", 3))).toBe("Glucose rising at least 3 mg/dL per minute");
    expect(summarizeCondition(chip(">", 3))).toBe("Glucose rising more than 3 mg/dL per minute");
    expect(summarizeCondition(chip(">=", -1))).toBe("Rate of change ≥ -1 mg/dL per minute");
    expect(summarizeCondition(chip("<", 0.5))).toBe("Rate of change < 0.5 mg/dL per minute");
  });

  it("joins composite OR with the word or", () => {
    const node: ConditionNode = {
      type: "composite",
      composite: {
        operator: "or",
        conditions: [
          defaultPayload("threshold"),
          { type: "trend", trend: { bucket: "rising_fast" } },
        ],
      },
    };
    expect(summarizeCondition(node)).toBe("Glucose below 70 mg/dL or Trend rising fast");
  });

  it("returns empty string for null/undefined input", () => {
    expect(summarizeCondition(null)).toBe("");
    expect(summarizeCondition(undefined)).toBe("");
  });

  it("renders a simple threshold below", () => {
    expect(summarizeCondition(defaultPayload("threshold"))).toBe("Glucose below 70 mg/dL");
  });

  it("renders a threshold above", () => {
    const node: ConditionNode = {
      type: "threshold",
      threshold: { operator: ">", value: 200 },
    };
    expect(summarizeCondition(node)).toBe("Glucose above 200 mg/dL");
  });

  it("renders a threshold with an inclusive operator by its symbol", () => {
    const node: ConditionNode = {
      type: "threshold",
      threshold: { operator: "<=", value: 70 },
    };
    expect(summarizeCondition(node)).toBe("Glucose ≤ 70 mg/dL");
    expect(
      summarizeCondition({ type: "threshold", threshold: { operator: ">=", value: 250 } })
    ).toBe("Glucose ≥ 250 mg/dL");
  });

  it("uses mmol/L when configured", () => {
    glucoseUnits.current = "mmol";
    try {
      expect(summarizeCondition(defaultPayload("threshold"))).toBe("Glucose below 3.9 mmol/L");
    } finally {
      glucoseUnits.current = "mg/dl";
    }
  });

  it("renders predicted with horizon", () => {
    expect(summarizeCondition(defaultPayload("predicted"))).toBe(
      "Predicted glucose ≤ 70 mg/dL in 30 minutes"
    );
  });

  it("renders trend buckets", () => {
    const node: ConditionNode = {
      type: "trend",
      trend: { bucket: "falling_fast" },
    };
    expect(summarizeCondition(node)).toBe("Trend falling fast");
  });

  it("renders time-of-day window", () => {
    const node: ConditionNode = {
      type: "time_of_day",
      time_of_day: { from: "22:00", to: "06:00" },
    };
    expect(summarizeCondition(node)).toBe("Between 22:00 and 06:00");
  });

  it("renders sustained as suffix", () => {
    const node: ConditionNode = {
      type: "sustained",
      sustained: { minutes: 15, child: defaultPayload("threshold") },
    };
    expect(summarizeCondition(node)).toBe("Glucose below 70 mg/dL for 15 minutes");
  });

  it("formats hour-aligned minute durations as hours", () => {
    const node: ConditionNode = {
      type: "sustained",
      sustained: { minutes: 120, child: defaultPayload("threshold") },
    };
    expect(summarizeCondition(node)).toBe("Glucose below 70 mg/dL for 2 hours");
  });

  it("renders an age or a data age in the largest unit that holds its minutes exactly", () => {
    expect(
      summarizeCondition({ type: "site_age", site_age: { operator: ">=", minutes: 4320 } })
    ).toBe("Site age ≥ 3 days");
    expect(
      summarizeCondition({ type: "site_age", site_age: { operator: ">=", minutes: 4380 } })
    ).toBe("Site age ≥ 73 hours");
    expect(
      summarizeCondition({ type: "sensor_age", sensor_age: { operator: ">", minutes: 14400 } })
    ).toBe("Sensor age > 10 days");
    expect(
      summarizeCondition({ type: "sensor_age", sensor_age: { operator: ">", minutes: 14430 } })
    ).toBe("Sensor age > 14,430 minutes");
    expect(
      summarizeCondition({ type: "staleness", staleness: { operator: ">=", minutes: 15 } })
    ).toBe("Sensor data age ≥ 15 minutes");
  });

  it("joins composite AND with the word and", () => {
    const node: ConditionNode = {
      type: "composite",
      composite: {
        operator: "and",
        conditions: [defaultPayload("threshold"), { type: "trend", trend: { bucket: "falling" } }],
      },
    };
    expect(summarizeCondition(node)).toBe("Glucose below 70 mg/dL and Trend falling");
  });

  it("brackets a nested OR group inside an outer AND", () => {
    const node: ConditionNode = {
      type: "composite",
      composite: {
        operator: "and",
        conditions: [
          {
            type: "composite",
            composite: {
              operator: "or",
              conditions: [
                defaultPayload("threshold"),
                { type: "trend", trend: { bucket: "falling" } },
              ],
            },
          },
          defaultPayload("predicted"),
        ],
      },
    };
    expect(summarizeCondition(node)).toBe(
      "(Glucose below 70 mg/dL or Trend falling) and Predicted glucose ≤ 70 mg/dL in 30 minutes"
    );
  });

  it("does not bracket a same-operator nested group", () => {
    const node: ConditionNode = {
      type: "composite",
      composite: {
        operator: "and",
        conditions: [
          {
            type: "composite",
            composite: {
              operator: "and",
              conditions: [
                { type: "iob", iob: { operator: ">=", value: 1 } },
                { type: "cob", cob: { operator: ">=", value: 10 } },
              ],
            },
          },
          defaultPayload("threshold"),
        ],
      },
    };
    expect(summarizeCondition(node)).toBe(
      "Insulin on board ≥ 1 U and Carbs on board ≥ 10 g and Glucose below 70 mg/dL"
    );
  });

  it("wraps NOT with parentheses", () => {
    const node: ConditionNode = {
      type: "not",
      not: { child: defaultPayload("threshold") },
    };
    expect(summarizeCondition(node)).toBe("Not (Glucose below 70 mg/dL)");
  });

  it("renders alert_state with a name resolver", () => {
    const node: ConditionNode = {
      type: "alert_state",
      alert_state: { alert_id: "abc-123-def", state: "firing", for_minutes: 2 },
    };
    expect(summarizeCondition(node, { resolveAlertName: () => "Approaching Low" })).toBe(
      "Alert Approaching Low firing for 2 minutes"
    );
  });

  it("falls back to a short id when no resolver is provided", () => {
    const node: ConditionNode = {
      type: "alert_state",
      alert_state: { alert_id: "01234567-89ab-cdef-0123-456789abcdef", state: "firing" },
    };
    expect(summarizeCondition(node)).toBe("Alert abcdef firing");
  });

  it("writes a count of one in the singular and a larger count in the plural", () => {
    const sustained = (minutes: number): ConditionNode => ({
      type: "sustained",
      sustained: { minutes, child: defaultPayload("threshold") },
    });
    expect(summarizeCondition(sustained(1))).toBe("Glucose below 70 mg/dL for 1 minute");
    expect(summarizeCondition(sustained(60))).toBe("Glucose below 70 mg/dL for 1 hour");
    expect(summarizeCondition(sustained(90))).toBe("Glucose below 70 mg/dL for 90 minutes");
    expect(summarizeCondition(sustained(1440))).toBe("Glucose below 70 mg/dL for 1 day");
    expect(
      summarizeCondition({ type: "site_age", site_age: { operator: ">=", minutes: 1440 } })
    ).toBe("Site age ≥ 1 day");
    expect(summarizeCondition({ type: "site_age", site_age: { operator: ">=", minutes: 0 } })).toBe(
      "Site age ≥ 0 minutes"
    );
    expect(
      summarizeCondition({ type: "loop_stale", loop_stale: { operator: ">", minutes: 1 } })
    ).toBe("Loop stale > 1 minute");
    expect(
      summarizeCondition({
        type: "loop_enaction_stale",
        loop_enaction_stale: { operator: ">", minutes: 60 },
      })
    ).toBe("Loop enaction stale > 1 hour");
    expect(summarizeCondition({ type: "signal_loss", signal_loss: { timeout_minutes: 1 } })).toBe(
      "No data for at least 1 minute"
    );
    expect(
      summarizeCondition({
        type: "time_since_last_carb",
        time_since_last_carb: { operator: AlertComparisonOperator.Gt, minutes: 90 },
      })
    ).toBe("Time since last carb > 90 minutes");
    expect(
      summarizeCondition({
        type: "time_since_last_bolus",
        time_since_last_bolus: { operator: AlertComparisonOperator.Gt, minutes: 120 },
      })
    ).toBe("Time since last bolus > 2 hours");
    expect(
      summarizeCondition({
        type: "time_since_last_fluid",
        time_since_last_fluid: { operator: AlertComparisonOperator.Gte, minutes: 180 },
      })
    ).toBe("Time since last fluid ≥ 3 hours");
    const transmitterAge = (value: number, clear_margin?: number): ConditionNode => ({
      type: "transmitter_battery",
      transmitter_battery: {
        metric: TransmitterBatteryMetric.Days,
        operator: ">=",
        value,
        clear_margin,
      },
    });
    expect(summarizeCondition(transmitterAge(1))).toBe("Transmitter age ≥ 1 day");
    expect(summarizeCondition(transmitterAge(90))).toBe("Transmitter age ≥ 90 days");
    expect(summarizeCondition(transmitterAge(90, 1))).toBe(
      "Transmitter age ≥ 90 days, clear margin 1 day"
    );
    expect(
      summarizeCondition({
        type: "transmitter_battery",
        transmitter_battery: {
          metric: TransmitterBatteryMetric.VoltageA,
          operator: "<",
          value: 290,
          clear_margin: 5,
        },
      })
    ).toBe("Transmitter voltage A < 290, clear margin 5");
  });

  it("renders tracker age with hour-aligned minutes as hours, and with day-aligned minutes as days", () => {
    const node: ConditionNode = {
      type: "tracker_age",
      tracker_age: {
        tracker_definition_id: "abc-123",
        operator: ">=",
        minutes: 300,
      },
    };
    expect(summarizeCondition(node)).toBe("Tracker age ≥ 5 hours");
    node.tracker_age!.minutes = 2880;
    expect(summarizeCondition(node)).toBe("Tracker age ≥ 2 days");
  });

  it("keeps the sign on a negative tracker age", () => {
    const node: ConditionNode = {
      type: "tracker_age",
      tracker_age: {
        tracker_definition_id: "abc-123",
        operator: "<=",
        minutes: -120,
      },
    };
    expect(summarizeCondition(node)).toBe("Tracker age ≤ -2 hours");
    node.tracker_age!.minutes = -60;
    expect(summarizeCondition(node)).toBe("Tracker age ≤ -1 hour");
    node.tracker_age!.minutes = -1;
    expect(summarizeCondition(node)).toBe("Tracker age ≤ -1 minute");
    node.tracker_age!.minutes = 0;
    expect(summarizeCondition(node)).toBe("Tracker age ≤ 0 minutes");
  });

  it("renders DND with sustained duration", () => {
    const node: ConditionNode = {
      type: "do_not_disturb",
      do_not_disturb: { is_active: true, for_minutes: 30 },
    };
    expect(summarizeCondition(node)).toBe("Do not disturb on for 30 minutes");
  });

  it.each<[string, ConditionNode]>([
    [
      "Temp basal rate > 1.5 U/h",
      {
        type: "temp_basal",
        temp_basal: { metric: TempBasalMetric.Rate, operator: ">", value: 1.5 },
      },
    ],
    [
      "Temp basal > 120% of scheduled",
      {
        type: "temp_basal",
        temp_basal: { metric: TempBasalMetric.PercentOfScheduled, operator: ">", value: 120 },
      },
    ],
    [
      "Pump suspended for 30 minutes",
      { type: "pump_suspended", pump_suspended: { is_active: true, for_minutes: 30 } },
    ],
    [
      "Sleep session active",
      { type: "sleep_session_active", sleep_session_active: { is_active: true } },
    ],
    [
      "No sleep session active",
      { type: "sleep_session_active", sleep_session_active: { is_active: false } },
    ],
  ])("says the unit, the time held and the opposite: %s", (summary, node) => {
    expect(summarizeCondition(node)).toBe(summary);
  });

  it("renders a pump mode from the wire enum member, not the raw value", () => {
    const node: ConditionNode = {
      type: "pump_state",
      pump_state: { mode: PumpModeState.EaseOff, is_active: true },
    };
    expect(summarizeCondition(node)).toBe("Pump easing off");
  });

  it("renders a negated pump mode from the wire enum member", () => {
    const node: ConditionNode = {
      type: "pump_state",
      pump_state: { mode: PumpModeState.Liberty, is_active: false },
    };
    expect(summarizeCondition(node)).toBe("Pump not in Liberty mode");
  });

  it("collapses a composite with a single child to that child", () => {
    const node: ConditionNode = {
      type: "composite",
      composite: { operator: "and", conditions: [defaultPayload("threshold")] },
    };
    expect(summarizeCondition(node)).toBe("Glucose below 70 mg/dL");
  });

  it("names every glucose bucket in a bucket condition", () => {
    const node: ConditionNode = {
      type: "glucose_bucket",
      glucose_bucket: {
        buckets: [
          GlucoseBucket.VeryLow,
          GlucoseBucket.Low,
          GlucoseBucket.TightRange,
          GlucoseBucket.InRange,
          GlucoseBucket.High,
          GlucoseBucket.VeryHigh,
        ],
      },
    };
    expect(summarizeCondition(node)).toBe(
      "Glucose range: Very low, Low, Tight range, In range, High, or Very high"
    );
  });

  it("names every sensor state in a sensor state condition, with its minutes", () => {
    const node: ConditionNode = {
      type: "sensor_state",
      sensor_state: { states: Object.values(SensorState), for_minutes: 30 },
    };
    expect(summarizeCondition(node)).toBe(
      "Sensor state: Warm-up, OK, Calibration necessary, Error, Expired, or No value for 30 minutes"
    );
  });

  it("gives wuchale a chip it can extract for every state of every leaf", () => {
    const both = [true, false];
    const stateSpans = Object.values(StateSpanCategory).flatMap((category) =>
      both.map((is_active): ConditionNode => ({
        type: "state_span_active",
        state_span_active: { category, is_active },
      }))
    );
    const pumpModes = Object.values(PumpModeState).flatMap((mode) =>
      both.map((is_active): ConditionNode => ({
        type: "pump_state",
        pump_state: { mode, is_active },
      }))
    );
    const alertStates = ["firing", "delivered", "unacknowledged", "acknowledged", "other"].map(
      (state): ConditionNode => ({
        type: "alert_state",
        alert_state: { alert_id: "abc-123", state },
      })
    );
    const trends = ["falling_fast", "falling", "flat", "rising", "rising_fast", "other"].map(
      (bucket): ConditionNode => ({ type: "trend", trend: { bucket } })
    );
    const sleep = both.map((is_active): ConditionNode => ({
      type: "sleep_session_active",
      sleep_session_active: { is_active },
    }));
    const buckets = Object.values(GlucoseBucket).map((bucket): ConditionNode => ({
      type: "glucose_bucket",
      glucose_bucket: { buckets: [bucket] },
    }));
    const sensorStates = Object.values(SensorState).map((state): ConditionNode => ({
      type: "sensor_state",
      sensor_state: { states: [state] },
    }));
    const defaults = LEAF_FACTS.map((fact) => defaultPayload(fact.kind));
    const nodes = [
      ...defaults,
      ...stateSpans,
      ...pumpModes,
      ...alertStates,
      ...trends,
      ...sleep,
      ...buckets,
      ...sensorStates,
    ];
    for (const node of nodes) {
      const chip = summarizeCondition(node);
      expect(chip, JSON.stringify(node)).toMatch(/^\p{Lu}/u);
      expect(chip, JSON.stringify(node)).not.toMatch(/^([A-Z]|\P{L})+$/u);
    }
  });
});

describe("alertWeekdayLabel", () => {
  it("returns a day the enum does not hold as it came", () => {
    expect(alertWeekdayLabel("someday" as AlertWeekday)).toBe("someday");
  });
});
