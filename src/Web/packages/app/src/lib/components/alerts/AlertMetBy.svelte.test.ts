import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it } from "vitest";
import {
  AlertConditionType,
  AlertLimitFact,
  ForecastCurve,
  SensorRangeSide,
  type AlertMetPoint,
} from "@nocturne/api-client";
import AlertMetBy from "./AlertMetBy.svelte";

const lines = () =>
  page
    .getByRole("listitem")
    .elements()
    .map((line) => line.textContent);

describe("AlertMetBy", () => {
  it("names the curve, the value and the time ahead, and the loop's values", async () => {
    const points: AlertMetPoint[] = [
      {
        leafId: 0,
        kind: AlertConditionType.Predicted,
        curve: ForecastCurve.Cob,
        offsetMinutes: 25,
        value: 62,
      },
      {
        leafId: 1,
        kind: AlertConditionType.EventualGlucose,
        value: 60,
        limit: 70,
        limitFact: AlertLimitFact.TargetLow,
        limitOffset: -10,
      },
      { leafId: 2, kind: AlertConditionType.CarbsRequired, value: 12 },
    ];
    await render(AlertMetBy, { points });

    expect(lines()).toEqual([
      "COB forecast: 62 mg/dL in 25 minutes",
      "Eventual glucose: 60 mg/dL, limit 70 mg/dL (target low minus 10 mg/dL)",
      "Carbs needed: 12 g",
    ]);
  });

  it("says that glucose is there now when the forecast starts past the limit", async () => {
    const point = {
      kind: AlertConditionType.Predicted,
      curve: ForecastCurve.Iob,
      offsetMinutes: 0,
    };
    await render(AlertMetBy, {
      points: [
        { ...point, value: 66 },
        { ...point, value: 390, outsideSensorRange: SensorRangeSide.Above },
        { ...point, value: 66, limit: 70, limitFact: AlertLimitFact.TargetLow },
      ],
    });

    expect(lines()).toEqual([
      "Glucose now: 66 mg/dL",
      "Glucose now (estimate): 390 mg/dL",
      "Glucose now: 66 mg/dL, limit 70 mg/dL (target low)",
    ]);
  });

  it("says HIGH for a reading that was past the sensor's range", async () => {
    const point = { kind: AlertConditionType.Threshold, value: 401, limit: 180 };
    await render(AlertMetBy, {
      points: [
        {
          ...point,
          limitFact: AlertLimitFact.TargetHigh,
          outsideSensorRange: SensorRangeSide.Above,
        },
        {
          kind: AlertConditionType.Predicted,
          curve: ForecastCurve.Iob,
          offsetMinutes: 20,
          value: 390,
          outsideSensorRange: SensorRangeSide.Above,
        },
      ],
    });

    expect(lines()).toEqual([
      "Glucose: HIGH, limit 180 mg/dL (target high)",
      "IOB forecast (estimate): 390 mg/dL in 20 minutes",
    ]);
  });

  it.each([
    [undefined, "limit HIGH (latest glucose)"],
    [-30, "limit (estimate) 371 mg/dL (latest glucose minus 30 mg/dL)"],
  ])("marks a limit taken from such a reading, offset %s", async (limitOffset, text) => {
    const point: AlertMetPoint = {
      kind: AlertConditionType.EventualGlucose,
      value: 360,
      limit: 401 + (limitOffset ?? 0),
      limitFact: AlertLimitFact.LatestGlucose,
      limitOffset,
      outsideSensorRange: SensorRangeSide.Above,
    };
    await render(AlertMetBy, { points: [point] });

    expect(lines()[0]).toContain(text);
  });

  it.each([
    ["no points", undefined],
    ["an empty list", []],
    ["only a kind it has no words for", [{ kind: AlertConditionType.Iob, value: 2 }]],
  ])("shows nothing for %s", async (_, points) => {
    await render(AlertMetBy, { points });

    expect(page.getByTestId("alert-met-by").elements()).toHaveLength(0);
  });
});
