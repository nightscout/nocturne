import { describe, expect, it } from "vitest";
import type { ChartLabels } from "./labels.js";
import type { GlucoseUnits } from "./format.js";
import { transformChartData } from "./transform.js";
import { markerHoverPoint } from "./marker-hover.js";
import { drawnForecast, type PredictionData } from "./predictions.js";
import { PredictionDisplayMode } from "./enums.js";
import {
  bgCheckTooltipRow,
  glucoseTooltipRow,
  invalidReadingTooltipRow,
  noteTooltipRows,
  readingValue,
  unsmoothedTooltipRow,
} from "./tooltip-rows.js";
import { createLegendState } from "./legend-state.svelte.js";
import { createStaticChartView } from "./view/chart-data-view.svelte.js";
import { TREATMENT_PROXIMITY_MS } from "./view/proximity.js";

const MINUTE = 60_000;
const FROM = Date.UTC(2026, 0, 6, 0, 0);
const at = (minutes: number) => new Date(FROM + minutes * MINUTE);

const format = { locale: "en-US", hour12: false };

function chartWithCheck(glucoseUnits: GlucoseUnits, mgdl = 126, locale = "en-US") {
  const view = createStaticChartView({
    data: transformChartData({
      maxBasalRate: 0,
      maxIob: 0,
      minIob: 0,
      maxCob: 0,
      bgCheckMarkers: [{ time: at(30).getTime(), glucose: mgdl, glucoseType: "Finger" }],
    }),
    range: { from: at(0), to: at(60) },
  });
  return {
    view,
    glucoseUnits,
    format: { ...format, locale },
    labels: { fingerstickBg: "Fingerstick BG" } as ChartLabels,
  };
}

describe("noteTooltipRows", () => {
  const note = (id: string, minutes: number, author?: string) => ({
    id,
    time: at(minutes).getTime(),
    text: `text ${id}`,
    author,
    standsAlone: false,
  });
  const chart = {
    view: createStaticChartView({
      data: transformChartData({
        maxBasalRate: 0,
        maxIob: 0,
        minIob: 0,
        maxCob: 0,
        notes: [note("late", 32), note("early", 28, "Anna"), note("far", 35)],
      }),
      range: { from: at(0), to: at(60) },
    }),
    labels: {
      note: "Note",
      noteFrom: (author: string) => `Note from ${author}`,
    } as ChartLabels,
  };

  it("lists every note near the time, oldest first, with its writer", () => {
    expect(noteTooltipRows(chart, at(30))).toMatchObject([
      { id: "early", label: "Note from Anna", value: "text early" },
      { id: "late", label: "Note", value: "text late" },
    ]);
  });
});

describe("bgCheckTooltipRow", () => {
  it("writes the reading in the person's unit, as the glucose row does", () => {
    expect(bgCheckTooltipRow(chartWithCheck("mg/dl"), at(31))).toMatchObject({
      label: "Fingerstick BG",
      value: "126 mg/dL",
    });
    expect(bgCheckTooltipRow(chartWithCheck("mmol", 140), at(31))?.value).toBe("7.8 mmol/L");
  });

  it("keeps the trailing zero and the decimal mark of the locale in mmol/L", () => {
    expect(bgCheckTooltipRow(chartWithCheck("mmol", 180, "en-US"), at(31))?.value).toBe(
      "10.0 mmol/L"
    );
    expect(bgCheckTooltipRow(chartWithCheck("mmol", 180, "de-DE"), at(31))?.value).toBe(
      "10,0 mmol/L"
    );
  });

  it("colours the row by the range the reading falls in", () => {
    expect(bgCheckTooltipRow(chartWithCheck("mg/dl", 126), at(30))?.color).toBe(
      "var(--glucose-in-range)"
    );
    expect(bgCheckTooltipRow(chartWithCheck("mg/dl", 300), at(30))?.color).toBe(
      "var(--glucose-very-high)"
    );
  });

  it("has no row when no check is near", () => {
    expect(bgCheckTooltipRow(chartWithCheck("mg/dl"), at(55))).toBeUndefined();
  });

  it("takes the check nearest the time, the earlier one on a tie", () => {
    const view = createStaticChartView({
      data: transformChartData({
        maxBasalRate: 0,
        maxIob: 0,
        minIob: 0,
        maxCob: 0,
        bgCheckMarkers: [
          { time: at(28).getTime(), glucose: 100 },
          { time: at(31).getTime(), glucose: 110 },
        ],
      }),
      range: { from: at(0), to: at(60) },
    });
    const chart = {
      view,
      glucoseUnits: "mg/dl" as const,
      format,
      labels: { fingerstickBg: "Fingerstick BG" } as ChartLabels,
    };

    expect(bgCheckTooltipRow(chart, at(30))?.value).toBe("110 mg/dL");
    expect(bgCheckTooltipRow(chart, at(29.5))?.value).toBe("100 mg/dL");
  });

  it("reaches up to, but not including, the treatment proximity", () => {
    const chart = chartWithCheck("mg/dl");
    const check = at(30).getTime();
    expect(bgCheckTooltipRow(chart, new Date(check + TREATMENT_PROXIMITY_MS - 1))).toBeDefined();
    expect(bgCheckTooltipRow(chart, new Date(check + TREATMENT_PROXIMITY_MS))).toBeUndefined();
  });
});

describe("invalidReadingTooltipRow", () => {
  function chartWithInvalidReading(glucoseUnits: GlucoseUnits) {
    const view = createStaticChartView({
      data: transformChartData({
        maxBasalRate: 0,
        maxIob: 0,
        minIob: 0,
        maxCob: 0,
        glucoseData: [{ time: at(25).getTime(), sgv: 120 }],
        invalidGlucoseData: [{ time: at(30).getTime(), sgv: 40 }],
      }),
      range: { from: at(0), to: at(60) },
    });
    return { view, glucoseUnits, format, labels: { sensorError: "Sensor error" } as ChartLabels };
  }

  it("names a reading the sensor marked invalid apart from the glucose series", () => {
    const chart = chartWithInvalidReading("mg/dl");

    expect(chart.view.glucoseData.map((p) => p.sgv)).toEqual([120]);
    expect(invalidReadingTooltipRow(chart, { time: at(27), sgv: 120, color: "" })).toMatchObject({
      label: "Sensor error",
      value: "40 mg/dL",
      color: "var(--muted-foreground)",
    });
  });

  it("names the hovered reading when the sensor marked it invalid, which the pointer can land on", () => {
    const chart = chartWithInvalidReading("mg/dl");
    const [trusted, invalid] = chart.view.hoverGlucoseData;

    expect([trusted.sgv, invalid.sgv]).toEqual([120, 40]);
    expect(chart.view.finders.isInvalidReading(invalid)).toBe(true);
    expect(chart.view.finders.isInvalidReading(trusted)).toBe(false);
    expect(invalidReadingTooltipRow(chart, invalid)?.value).toBe("40 mg/dL");
  });

  it("has no row when no invalid reading is near", () => {
    const outOfReach = new Date(at(30).getTime() + TREATMENT_PROXIMITY_MS);
    expect(
      invalidReadingTooltipRow(chartWithInvalidReading("mg/dl"), {
        time: outOfReach,
        sgv: 100,
        color: "",
      })
    ).toBeUndefined();
  });
});

describe("readingValue", () => {
  const labels = { belowSensorRange: "LOW", aboveSensorRange: "HIGH" } as ChartLabels;
  const chart = { labels, glucoseUnits: "mg/dl" as GlucoseUnits, format };

  it("is the word for a reading past the sensor's range, which the transform keeps", () => {
    const [low, high, plain] = transformChartData({
      maxBasalRate: 0,
      maxIob: 0,
      minIob: 0,
      maxCob: 0,
      glucoseData: [
        { time: at(0).getTime(), sgv: 39, outsideSensorRange: "Below" },
        { time: at(5).getTime(), sgv: 401, outsideSensorRange: "Above" },
        { time: at(10).getTime(), sgv: 401 },
      ],
    }).glucoseData;

    expect([low, high, plain].map((r) => readingValue(chart, r))).toEqual([
      "LOW",
      "HIGH",
      "401 mg/dL",
    ]);
  });
});

describe("glucoseTooltipRow", () => {
  const chart = (thresholds?: { veryLow: number; low: number; high: number; veryHigh: number }) => {
    const view = createStaticChartView({
      data: transformChartData({
        maxBasalRate: 0,
        maxIob: 0,
        minIob: 0,
        maxCob: 0,
        thresholds,
        glucoseData: [45, 60, 100, 200, 300].map((sgv, i) => ({
          time: at(i * 5).getTime(),
          sgv,
        })),
        invalidGlucoseData: [{ time: at(40).getTime(), sgv: 41 }],
      }),
      range: { from: at(0), to: at(60) },
    });
    const labels = { glucose: "Glucose", forecast: "Forecast" } as ChartLabels;
    return { view, glucoseUnits: "mg/dl" as const, format, labels };
  };

  it("marks a reading with its own colour, by the person's thresholds", () => {
    const own = chart({ veryLow: 54, low: 70, high: 180, veryHigh: 250 });

    expect(own.view.glucoseData.map((p) => glucoseTooltipRow(own, p))).toEqual(
      [
        [45, "very-low"],
        [60, "low"],
        [100, "in-range"],
        [200, "high"],
        [300, "very-high"],
      ].map(([sgv, range]) => ({
        label: "Glucose",
        value: `${sgv} mg/dL`,
        color: `var(--glucose-${range})`,
      }))
    );
  });

  it.each(Object.values(PredictionDisplayMode))(
    "calls a point of the %s forecast a forecast",
    (mode) => {
      const curve = [{ timestamp: at(30).getTime(), value: 140 }];
      const curves = { main: curve, iobOnly: curve, zeroTemp: curve, uam: curve, cob: curve };

      for (const [point] of drawnForecast(curves, mode)) {
        expect(glucoseTooltipRow(chart(), point)).toEqual({
          label: "Forecast",
          value: "140 mg/dL",
          color: "var(--pred-main)",
        });
      }
    }
  );

  it("marks a value of a forecast that starts past the sensor's range as an estimate", () => {
    const shown = chart();
    const labels = { ...shown.labels, forecastEstimate: "Forecast (estimate)" };
    const view = { ...shown.view, predictionData: { isEstimate: true } as PredictionData };

    expect(
      glucoseTooltipRow({ ...shown, view, labels }, { time: at(30), sgv: 390, isForecast: true })
    ).toMatchObject({ label: "Forecast (estimate)", value: "390 mg/dL" });
  });

  it("writes a reading past the sensor's range as the word, in its own colour", () => {
    const shown = chart();
    const labels = { ...shown.labels, aboveSensorRange: "HIGH" };
    const reading = { ...shown.view.glucoseData[4], outsideSensorRange: "Above" };

    expect(glucoseTooltipRow({ ...shown, labels }, reading)).toEqual({
      label: "Glucose",
      value: "HIGH",
      color: reading.color,
    });
  });

  it("writes no number for the unsmoothed value of a reading past the sensor's range", () => {
    const shown = chart();
    const labels = { ...shown.labels, unsmoothed: "Unsmoothed", belowSensorRange: "LOW" };
    const legend = { ...createLegendState(), unsmoothed: true };
    const within = { ...shown.view.glucoseData[0], unsmoothed: 38 };
    const value = (reading: typeof within) =>
      unsmoothedTooltipRow({ ...shown, labels, legend }, reading)?.value;

    expect(value(within)).toBe("38 mg/dL");
    expect(value({ ...within, outsideSensorRange: "Below" })).toBe("LOW");
  });

  it("has no row for a marker, nor for a reading the sensor marked invalid", () => {
    const shown = chart();

    expect(glucoseTooltipRow(shown, markerHoverPoint(at(3)))).toBeUndefined();
    expect(glucoseTooltipRow(shown, shown.view.invalidGlucoseData[0])).toBeUndefined();
  });
});
