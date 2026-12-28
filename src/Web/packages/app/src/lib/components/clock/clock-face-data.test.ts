import { describe, it, expect, vi } from "vitest";

vi.mock("#lib/constants/scope-labels.svelte.js", () => ({
  scopeLabels: () => ({ "treatments.read": "View treatments" }),
}));
import { servedChartOptions } from "#lib/test-fixtures/served-chart-options.js";
import {
  NotificationUrgency,
  TrackerCategory,
  type ClockFaceConfig,
  type ClockFaceData,
  type ClockPartAccessDto,
} from "@nocturne/api-client";
import {
  canAdd,
  chartFlag,
  chartShapeOf,
  clockDefaultsOf,
  dataShapeOf,
  faceDrawsChart,
  faceReadsData,
  missingScopeFor,
  missingScopeReason,
  visibleTrackers,
} from "./clock-face-data.svelte";

const SITE = "0196c3a0-0000-7000-8000-000000000001";
const SENSOR = "0196c3a0-0000-7000-8000-000000000002";

const PAST = "2026-01-01T00:00:00Z";
const LATER = "2026-01-03T00:00:00Z";
const NOW = Date.parse("2026-01-02T00:00:00Z");

const data: ClockFaceData = {
  trackers: [
    {
      definitionId: SITE,
      name: "Site",
      category: TrackerCategory.Cannula,
      urgency: NotificationUrgency.Info,
      shownFrom: { "": PAST, info: PAST },
    },
    {
      definitionId: SENSOR,
      name: "Sensor",
      category: TrackerCategory.Sensor,
      urgency: NotificationUrgency.Hazard,
      shownFrom: { "": PAST, info: PAST, warn: PAST, hazard: PAST, urgent: LATER },
    },
  ],
};

const names = (element: Parameters<typeof visibleTrackers>[0], now = NOW) =>
  visibleTrackers(element, data, now).map((t) => t.name);

describe("visibleTrackers", () => {
  it("shows the tracker a tracker element names, and no other", () => {
    expect(names({ type: "tracker", definitionId: SITE })).toEqual(["Site"]);
    expect(names({ type: "tracker" })).toEqual([]);
  });

  it("shows every tracker in a trackers element's categories, or all of them when it names none", () => {
    expect(names({ type: "trackers", categories: ["Sensor"] })).toEqual(["Sensor"]);
    expect(names({ type: "trackers", categories: [] })).toEqual(["Site", "Sensor"]);
  });

  it("reads each element's own show time, by the threshold it is written with", () => {
    expect(names({ type: "trackers", visibilityThreshold: "warn" })).toEqual(["Sensor"]);
    expect(names({ type: "trackers", visibilityThreshold: "info" })).toEqual(["Site", "Sensor"]);
    expect(names({ type: "trackers" })).toEqual(["Site", "Sensor"]);
    expect(names({ type: "trackers", visibilityThreshold: "" })).toEqual(["Site", "Sensor"]);
  });

  it("shows a tracker once its show time passes, and not before", () => {
    const urgent = { type: "trackers", visibilityThreshold: "urgent" };
    expect(names(urgent, Date.parse(LATER) - 1)).toEqual([]);
    expect(names(urgent, Date.parse(LATER))).toEqual(["Sensor"]);
  });

  it("shows nothing for a threshold the server gave no time for", () => {
    expect(names({ type: "trackers", visibilityThreshold: "off" })).toEqual([]);
    expect(names({ type: "trackers", visibilityThreshold: "Warn" })).toEqual([]);
  });

  it("shows nothing before the face's values are read", () => {
    expect(visibleTrackers({ type: "trackers" }, null, NOW)).toEqual([]);
  });
});

describe("dataShapeOf", () => {
  const face: ClockFaceConfig = {
    rows: [
      {
        elements: [
          { type: "sg", size: 40, style: { color: "dynamic" } },
          { type: "summary", hours: 6, size: 14, style: { color: "muted" } },
        ],
      },
      { elements: [{ type: "tracker", definitionId: SITE, show: ["name"] }, { type: "chart" }] },
    ],
    settings: { glucoseUnits: "mmol" },
  };

  it("keeps only what decides the values the layout reads", () => {
    expect(dataShapeOf(face)).toEqual({
      rows: [
        {
          elements: [
            {
              type: "summary",
              hours: 6,
              minutesAhead: undefined,
              definitionId: undefined,
              visibilityThreshold: undefined,
            },
            {
              type: "tracker",
              hours: undefined,
              minutesAhead: undefined,
              definitionId: SITE,
              visibilityThreshold: undefined,
            },
          ],
        },
      ],
    });
  });

  it("keeps an element's visibility threshold, which decides the show times the server reads", () => {
    const shaped = dataShapeOf({
      rows: [{ elements: [{ type: "trackers", visibilityThreshold: "warn" }] }],
    });

    expect(shaped.rows![0].elements![0].visibilityThreshold).toBe("warn");
  });

  it("is unchanged by restyling the face", () => {
    const restyled = structuredClone(face);
    restyled.rows![0].elements![1].size = 30;
    restyled.settings!.glucoseUnits = "mg/dl";

    expect(JSON.stringify(dataShapeOf(restyled))).toBe(JSON.stringify(dataShapeOf(face)));
  });

  it("tells a face with values or a chart from one with neither", () => {
    expect(faceReadsData(face)).toBe(true);
    expect(faceDrawsChart(face)).toBe(true);
    expect(faceReadsData({ rows: [{ elements: [{ type: "sg" }, { type: "chart" }] }] })).toBe(
      false
    );
    expect(faceDrawsChart({ rows: [{ elements: [{ type: "iob" }] }] })).toBe(false);
  });
});

describe("faceReadsData", () => {
  it.each(["iob", "cob", "basal", "forecast", "summary", "tracker", "trackers"])(
    "reads values for a face that shows only %s beside its glucose",
    (type) => {
      expect(faceReadsData({ rows: [{ elements: [{ type: "sg" }, { type }] }] })).toBe(true);
    }
  );
});

describe("chartFlag", () => {
  it("reads a flag the chart sets and nothing else", () => {
    expect(chartFlag({ showBolus: false }, "showBolus")).toBe(false);
    expect(chartFlag({ showBolus: true }, "showCarbs")).toBeUndefined();
    expect(chartFlag({ predictionMinutes: 30 }, "predictionMinutes")).toBeUndefined();
    expect(chartFlag(undefined, "showBolus")).toBeUndefined();
  });
});

describe("chartShapeOf", () => {
  const parts: ClockPartAccessDto[] = [
    "showBolus",
    "showCarbs",
    "showIob",
    "showCob",
    "showBasal",
    "showDeviceEvents",
    "showTrackers",
    "showPredictions",
  ].map((feature) => ({ type: "chart", feature }));

  const face: ClockFaceConfig = {
    rows: [
      {
        elements: [
          { type: "sg", size: 40 },
          { type: "chart", hours: 6, width: 400, height: 200, chartConfig: { showBolus: true } },
        ],
      },
    ],
    settings: { glucoseUnits: "mmol" },
  };

  it("keeps only the charts, with what decides the window they draw", () => {
    expect(chartShapeOf(face, parts)).toStrictEqual({
      rows: [{ elements: [{ type: "chart", hours: 6, chartConfig: { showBolus: true } }] }],
    });
  });

  it("reads only the flags the server lists for a chart", () => {
    const listed: ClockPartAccessDto[] = [
      { type: "chart", feature: "showBolus" },
      { type: "chart" },
      { type: "forecast", feature: "showCarbs" },
    ];
    const set: ClockFaceConfig = {
      rows: [
        {
          elements: [
            {
              type: "chart",
              hours: 3,
              chartConfig: { showBolus: true, showCarbs: true, showIob: true },
            },
            { type: "chart", hours: 3 },
          ],
        },
      ],
    };

    expect(chartShapeOf(set, listed)).toStrictEqual({
      rows: [
        {
          elements: [
            { type: "chart", hours: 3, chartConfig: { showBolus: true } },
            { type: "chart", hours: 3, chartConfig: {} },
          ],
        },
      ],
    });
  });

  it("is unchanged by resizing a chart or restyling the face", () => {
    const restyled = structuredClone(face);
    restyled.rows![0].elements![1].width = 600;
    restyled.rows![0].elements![0].size = 30;
    restyled.settings!.glucoseUnits = "mg/dl";

    expect(JSON.stringify(chartShapeOf(restyled, parts))).toBe(
      JSON.stringify(chartShapeOf(face, parts))
    );
  });

  it("ignores the colour settings and the background flag, which the server does not read", () => {
    const restyled = structuredClone(face);
    Object.assign(restyled.rows![0].elements![1].chartConfig!, {
      lineColorMode: "single",
      lineColor: "#ff0000",
      asBackground: true,
    });

    expect(chartShapeOf(restyled, parts)).toEqual(chartShapeOf(face, parts));
  });

  it("keeps the forecast's minutes and mode, which the server cuts the forecast by", () => {
    const forecast = structuredClone(face);
    Object.assign(forecast.rows![0].elements![1].chartConfig!, {
      predictionMinutes: 120,
      predictionDisplayMode: "lines",
    });

    expect(chartShapeOf(forecast, parts).rows![0].elements![0].chartConfig).toMatchObject({
      predictionMinutes: 120,
      predictionDisplayMode: "lines",
    });
  });

  it("reads a chart saved without a chart config as one with no flags", () => {
    expect(
      chartShapeOf({ rows: [{ elements: [{ type: "chart", hours: 3 }] }] }, parts)
    ).toStrictEqual({
      rows: [{ elements: [{ type: "chart", hours: 3, chartConfig: {} }] }],
    });
  });

  it("changes with the hours, a track flag, or the forecast's minutes or mode", () => {
    const hours = structuredClone(face);
    hours.rows![0].elements![1].hours = 12;
    const flag = structuredClone(face);
    flag.rows![0].elements![1].chartConfig!.showIob = true;
    const minutes = structuredClone(face);
    minutes.rows![0].elements![1].chartConfig!.predictionMinutes = 120;
    const mode = structuredClone(face);
    mode.rows![0].elements![1].chartConfig!.predictionDisplayMode = "lines";

    expect(chartShapeOf(hours, parts)).not.toEqual(chartShapeOf(face, parts));
    expect(chartShapeOf(flag, parts)).not.toEqual(chartShapeOf(face, parts));
    expect(chartShapeOf(minutes, parts)).not.toEqual(chartShapeOf(face, parts));
    expect(chartShapeOf(mode, parts)).not.toEqual(chartShapeOf(face, parts));
  });

  it("reads the flags the server lists and no others", () => {
    const listed = [{ type: "chart", feature: "showBolus" }, { type: "iob" }];
    const flagged = structuredClone(face);
    Object.assign(flagged.rows![0].elements![1].chartConfig!, {
      showIob: true,
      showAlarms: true,
    });

    expect(chartShapeOf(flagged, listed)).toStrictEqual({
      rows: [
        {
          elements: [{ type: "chart", hours: 6, chartConfig: { showBolus: true } }],
        },
      ],
    });
  });
});

describe("missingScopeFor", () => {
  const parts: ClockPartAccessDto[] = [
    { type: "iob", missingScope: "treatments.read" },
    { type: "summary" },
    { type: "chart" },
    { type: "chart", feature: "showBolus", missingScope: "treatments.read" },
  ];

  it("reads the scope the API says the caller lacks for an element or a chart feature", () => {
    expect(missingScopeFor(parts, "iob")).toBe("treatments.read");
    expect(missingScopeFor(parts, "summary")).toBeNull();
    expect(missingScopeFor(parts, "chart")).toBeNull();
    expect(missingScopeFor(parts, "chart", "showBolus")).toBe("treatments.read");
  });

  it("lets nothing be added before the API answers", () => {
    expect(canAdd(undefined, "summary")).toBe(false);
    expect(canAdd(undefined, "chart", "showCarbs")).toBe(false);
  });

  it("lets a part be added that the API names no missing scope for", () => {
    expect(canAdd(parts, "summary")).toBe(true);
    expect(canAdd(parts, "iob")).toBe(false);
    expect(canAdd(parts, "chart", "showBolus")).toBe(false);
  });

  it("names the permission the caller needs", () => {
    expect(missingScopeReason("treatments.read")).toBe(
      'You need the "View treatments" permission.'
    );
  });
});

describe("clockDefaultsOf", () => {
  const options = { ...servedChartOptions, defaultHours: 5, defaultMinutesAhead: 45 };

  it("builds the defaults from what the API served", () => {
    expect(clockDefaultsOf(options)).toEqual({
      hours: 5,
      minutesAhead: 45,
      chart: servedChartOptions.chartDefaults,
    });
  });

  it.each([
    ["no options", undefined],
    ["no default hours", { ...options, defaultHours: undefined }],
    ["no default minutes ahead", { ...options, defaultMinutesAhead: undefined }],
    ["no chart defaults", { ...options, chartDefaults: undefined }],
    ["a chart default missing", { ...options, chartDefaults: { showIob: true } }],
  ])("has none while the API served %s", (_name, served) => {
    expect(clockDefaultsOf(served)).toBeNull();
  });
});
