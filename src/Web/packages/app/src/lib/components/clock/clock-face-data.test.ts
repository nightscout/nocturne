import { describe, it, expect, vi } from "vitest";

vi.mock("#lib/constants/scope-labels.svelte.js", () => ({
  scopeLabels: () => ({ "treatments.read": "View treatments" }),
}));
import {
  NotificationUrgency,
  TrackerCategory,
  type ClockFaceConfig,
  type ClockFaceData,
  type ClockPartAccessDto,
} from "@nocturne/api-client";
import {
  canAdd,
  chartShapeOf,
  dataShapeOf,
  faceDrawsChart,
  faceReadsData,
  missingScopeFor,
  missingScopeReason,
  visibleTrackers,
} from "./clock-face-data.svelte";

const SITE = "0196c3a0-0000-7000-8000-000000000001";
const SENSOR = "0196c3a0-0000-7000-8000-000000000002";

const data: ClockFaceData = {
  trackers: [
    { definitionId: SITE, name: "Site", category: TrackerCategory.Cannula, urgency: NotificationUrgency.Info },
    { definitionId: SENSOR, name: "Sensor", category: TrackerCategory.Sensor, urgency: NotificationUrgency.Hazard },
  ],
};

const names = (element: Parameters<typeof visibleTrackers>[0]) =>
  visibleTrackers(element, data).map((t) => t.name);

describe("visibleTrackers", () => {
  it("shows the tracker a tracker element names, and no other", () => {
    expect(names({ type: "tracker", definitionId: SITE })).toEqual(["Site"]);
    expect(names({ type: "tracker" })).toEqual([]);
  });

  it("shows every tracker in a trackers element's categories, or all of them when it names none", () => {
    expect(names({ type: "trackers", categories: ["Sensor"] })).toEqual(["Sensor"]);
    expect(names({ type: "trackers", categories: [] })).toEqual(["Site", "Sensor"]);
  });

  it("hides a tracker below the element's visibility threshold", () => {
    expect(names({ type: "trackers", visibilityThreshold: "warn" })).toEqual(["Sensor"]);
    expect(names({ type: "trackers", visibilityThreshold: "urgent" })).toEqual([]);
    expect(names({ type: "tracker", definitionId: SITE, visibilityThreshold: "always" })).toEqual(["Site"]);
  });

  it("shows a tracker at exactly the element's visibility threshold", () => {
    expect(names({ type: "trackers", visibilityThreshold: "hazard" })).toEqual([
      "Sensor",
    ]);
    expect(names({ type: "trackers", visibilityThreshold: "info" })).toEqual([
      "Site",
      "Sensor",
    ]);
  });

  it("shows a tracker with no urgency only when the threshold is always", () => {
    const unscheduled: ClockFaceData = {
      trackers: [{ definitionId: SITE, name: "Site" }],
    };
    expect(visibleTrackers({ type: "trackers" }, unscheduled)).toHaveLength(1);
    expect(
      visibleTrackers(
        { type: "trackers", visibilityThreshold: "info" },
        unscheduled
      )
    ).toEqual([]);
  });

  it("reads the stored threshold in any letter case, and an unknown one as always", () => {
    expect(names({ type: "trackers", visibilityThreshold: "Hazard" })).toEqual([
      "Sensor",
    ]);
    expect(names({ type: "trackers", visibilityThreshold: "" })).toEqual([
      "Site",
      "Sensor",
    ]);
    expect(names({ type: "trackers", visibilityThreshold: "severe" })).toEqual([
      "Site",
      "Sensor",
    ]);
  });

  it("shows nothing at an off threshold", () => {
    expect(names({ type: "trackers", visibilityThreshold: "off" })).toEqual([]);
  });

  it("shows nothing before the face's values are read", () => {
    expect(visibleTrackers({ type: "trackers" }, null)).toEqual([]);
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
            { type: "summary", hours: 6, minutesAhead: undefined, definitionId: undefined },
            { type: "tracker", hours: undefined, minutesAhead: undefined, definitionId: SITE },
          ],
        },
      ],
    });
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
    expect(faceReadsData({ rows: [{ elements: [{ type: "sg" }, { type: "chart" }] }] })).toBe(false);
    expect(faceDrawsChart({ rows: [{ elements: [{ type: "iob" }] }] })).toBe(false);
  });
});

describe("chartShapeOf", () => {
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
    expect(chartShapeOf(face)).toStrictEqual({
      rows: [{ elements: [{ type: "chart", hours: 6, chartConfig: { showBolus: true } }] }],
    });
  });

  it("is unchanged by resizing a chart or restyling the face", () => {
    const restyled = structuredClone(face);
    restyled.rows![0].elements![1].width = 600;
    restyled.rows![0].elements![0].size = 30;
    restyled.settings!.glucoseUnits = "mg/dl";

    expect(JSON.stringify(chartShapeOf(restyled))).toBe(JSON.stringify(chartShapeOf(face)));
  });

  it("ignores the colour settings and the background flag, which the server does not read", () => {
    const restyled = structuredClone(face);
    Object.assign(restyled.rows![0].elements![1].chartConfig!, {
      lineColorMode: "single",
      lineColor: "#ff0000",
      asBackground: true,
    });

    expect(chartShapeOf(restyled)).toEqual(chartShapeOf(face));
  });

  it("keeps the forecast's minutes and mode, which the server cuts the forecast by", () => {
    const forecast = structuredClone(face);
    Object.assign(forecast.rows![0].elements![1].chartConfig!, {
      predictionMinutes: 120,
      predictionDisplayMode: "lines",
    });

    expect(
      chartShapeOf(forecast).rows![0].elements![0].chartConfig
    ).toMatchObject({
      predictionMinutes: 120,
      predictionDisplayMode: "lines",
    });
  });

  it("reads a chart saved without a chart config as one with no flags", () => {
    expect(
      chartShapeOf({ rows: [{ elements: [{ type: "chart", hours: 3 }] }] })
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

    expect(chartShapeOf(hours)).not.toEqual(chartShapeOf(face));
    expect(chartShapeOf(flag)).not.toEqual(chartShapeOf(face));
    expect(chartShapeOf(minutes)).not.toEqual(chartShapeOf(face));
    expect(chartShapeOf(mode)).not.toEqual(chartShapeOf(face));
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
    expect(missingScopeReason("treatments.read")).toBe('You need the "View treatments" permission.');
  });
});
