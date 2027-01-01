import type {} from "@vitest/browser-playwright";
import { render } from "vitest-browser-svelte";
import { cdp, page, userEvent } from "vitest/browser";
import { resetLocalTimeZone } from "@internationalized/date";
import { afterEach, beforeEach, describe, expect, it, onTestFinished, vi } from "vitest";
import { page as appPage } from "$app/state";
import { openingKey } from "#lib/reports/opening.js";
import {
  pendingQuery,
  remoteCommand,
  remoteQuery,
  remoteQueryError,
} from "#lib/test-stubs/remote-resource.js";

const removeLab = vi.hoisted(() => vi.fn(() => undefined));
const createLab = vi.hoisted(() => vi.fn(() => undefined));
const asked = vi.hoisted(() => vi.fn<(query: string, arg?: unknown) => void>());

const timelinePoints = [
  {
    date: "2025-01-01",
    estimatedA1cPercent: 5.9,
    a1cDisplay: { percent: 5.9, mmolMol: 40.98375 },
    weightedAverageGlucoseMgdl: 169,
    readingCount: 100,
    daysWithData: 30,
  },
  {
    date: "2025-01-05",
    estimatedA1cPercent: 6.3,
    a1cDisplay: { percent: 6.3, mmolMol: 45.35535 },
    weightedAverageGlucoseMgdl: 180,
    readingCount: 100,
    daysWithData: 30,
  },
];

const labResults = [
  {
    id: "lab-result-1",
    measuredAt: "2025-01-03",
    valuePercent: 6.6,
    a1cDisplay: { percent: 6.6, mmolMol: 48.63405 },
    note: "Annual lab test",
  },
  {
    id: "lab-result-2",
    measuredAt: "2025-01-05",
    valuePercent: 6.4,
    a1cDisplay: { percent: 6.4, mmolMol: 46.44825 },
    note: "Same-day lab test",
  },
  {
    id: "lab-result-before-first-estimate",
    measuredAt: "2024-12-30",
    valuePercent: 6.1,
    a1cDisplay: { percent: 6.1, mmolMol: 43.16955 },
    note: "Before glucose history",
  },
];

const timeline = {
  year: 2025,
  points: timelinePoints,
  a1cReferences: {
    minimum: { percent: 4, mmolMol: 20.21865 },
    healthy: { percent: 5.7, mmolMol: 38.79795 },
    target: { percent: 7, mmolMol: 53.00565 },
    elevated: { percent: 9, mmolMol: 74.86365 },
    veryHigh: { percent: 14, mmolMol: 129.50865 },
    mmolMolPadding: 5.4645,
  },
};

vi.mock("#lib/api/generated/dataOverviews.generated.remote.js", () => ({
  getAvailableYears: () => {
    asked("years");
    return remoteQuery(() => ({ years: [2025] }));
  },
  getEHbA1cTimeline: (arg: unknown) => {
    asked("timeline", arg);
    return remoteQuery(() => timeline);
  },
}));

const createdLabResults: typeof labResults = [];
let unread: unknown;

vi.mock("#lib/api/generated/labHbA1cs.generated.remote.js", () => ({
  getAll: () => {
    asked("labs");
    return unread ?? remoteQuery(() => [...labResults, ...createdLabResults]);
  },
  create: remoteCommand(createLab),
  remove: remoteCommand(removeLab),
}));

import { applyPreferences } from "#lib/stores/appearance-store.svelte.js";
import { formatLocale, formatLongDate } from "#lib/utils/formatting.js";

const excluded = vi.hoisted(() => ({ asked: [] as string[] }));
vi.mock("#lib/api/generated/statistics.generated.remote.js", () => ({
  getExcludedTime: ({ startDate }: { startDate: string }) => {
    excluded.asked.push(startDate);
    return remoteQuery(() => ({ minutes: 90, periods: 1 }));
  },
}));

import PrintHarness, {
  printContexts,
} from "#lib/components/reports/ReportPrintHarness.test.svelte";
import EHbA1cPage from "./+page.svelte";

it("holds a print until it can say what each year leaves out", async () => {
  appPage.data = { effectivePermissions: ["glucose.read"], reportTimeZone: "UTC" };
  onTestFinished(() => {
    appPage.data = {};
  });
  await render(PrintHarness, { report: EHbA1cPage });
  await printContexts.at(-1)!.prepare();

  expect(excluded.asked).toEqual(["2025-01-01T00:00:00.000Z"]);
  await expect.element(page.getByText("2025: 1h 30m")).toBeVisible();
});

it("tells a share that lab results are not available, and offers no way to add one", async () => {
  appPage.data = { isShareHost: true, effectivePermissions: ["glucose.read", "reports.read"] };
  onTestFinished(() => {
    appPage.data = {};
  });
  await render(EHbA1cPage, {});

  await expect.element(page.getByText("Not available with your access: Lab results")).toBeVisible();
  await expect.element(page.getByText("No lab results added yet")).not.toBeInTheDocument();
  await expect
    .element(page.getByRole("button", { name: "Add lab result" }))
    .not.toBeInTheDocument();
});

it("marks the estimates that rest on readings past the range of the sensor", async () => {
  applyPreferences({ a1cName: "HbA1c", a1cUnits: "percent" });
  Object.assign(timelinePoints[0], { outsideSensorRange: { belowPercent: 0, abovePercent: 9 } });
  onTestFinished(() => {
    Object.assign(timelinePoints[0], { outsideSensorRange: undefined });
  });
  await render(EHbA1cPage, {});

  // The lowest estimate is of the first day; the latest and highest one is of the last.
  await expect.element(page.getByText(/≈5\.90%/)).toBeVisible();
  await expect.element(page.getByText(/6\.30%/).first()).toBeVisible();
  await expect.element(page.getByText(/≈6\.30%/)).not.toBeInTheDocument();
  await expect.element(page.getByTestId("sensor-range-note")).not.toBeInTheDocument();
});

describe("eHbA1c chart tooltips", () => {
  beforeEach(async () => {
    createLab.mockClear();
    applyPreferences({ a1cName: "HbA1c", a1cUnits: "percent" });
    await render(EHbA1cPage, {});
  });

  it("marks only All as pressed when all presets cover the full short history", async () => {
    const all = page.getByRole("button", { name: "All", exact: true });
    await expect.element(all).toHaveAttribute("aria-pressed", "true");
    for (const name of ["3 months", "6 months", "1 year"]) {
      await expect
        .element(page.getByRole("button", { name, exact: true }))
        .toHaveAttribute("aria-pressed", "false");
      await page.getByRole("button", { name, exact: true }).click();
      await expect.element(all).toHaveAttribute("aria-pressed", "true");
    }
  });
  it("labels a hovered lab marker as Lab result and the curve as eHbA1c", async () => {
    await expect.element(page.getByTestId("lab-marker").first()).toBeVisible();
    const chart = page.getByTestId("ehba1c-chart");
    const chartElement = (await chart.elements())[0] as HTMLElement;
    const chartBounds = chartElement.getBoundingClientRect();

    const marker = (await page.getByTestId("lab-marker").elements())[0] as SVGPolygonElement;
    const markerBounds = marker.getBoundingClientRect();
    await userEvent.hover(chart, {
      position: {
        x: markerBounds.x - chartBounds.x + markerBounds.width / 2,
        y: markerBounds.y - chartBounds.y + markerBounds.height / 2,
      },
    });
    const tooltip = page.getByTestId("ehba1c-tooltip");
    await expect.element(tooltip).toBeVisible();
    let tooltipText = (await tooltip.elements())[0].textContent ?? "";
    expect(tooltipText).toContain("Lab result");
    expect(tooltipText).toContain("Annual lab test");
    expect(tooltipText).not.toContain("eHbA1c");

    const line = (await page.getByTestId("ehba1c-line").elements())[0] as SVGPathElement;
    const screenLineEnd = line.getPointAtLength(line.getTotalLength() - 1);
    const matrix = line.getScreenCTM();
    if (!matrix) throw new Error("eHbA1c curve is not positioned in the chart");
    const linePoint = new DOMPoint(screenLineEnd.x, screenLineEnd.y).matrixTransform(matrix);

    await userEvent.hover(chart, {
      position: {
        x: linePoint.x - chartBounds.x,
        y: linePoint.y - chartBounds.y,
      },
    });
    await expect.element(tooltip).toBeVisible();
    tooltipText = (await tooltip.elements())[0].textContent ?? "";
    expect(tooltipText).toContain("eHbA1c");
    expect(tooltipText).toContain("Lab result");
    expect(tooltipText).toContain("Same-day lab test");
  });

  it("uses global names and units while preserving the estimate prefix and lab distinction", async () => {
    applyPreferences({ a1cName: "A1c", a1cUnits: "mmol/mol" });
    await expect.element(page.getByTestId("lab-marker").first()).toBeVisible();
    await expect.element(page.getByText("Estimated A1c (eA1c)", { exact: true })).toBeVisible();
    await expect.element(page.getByLabelText("Result (mmol/mol)")).toBeVisible();
    await expect
      .element(page.getByTestId("lab-marker").first())
      .toMatchTextContent("48.6 mmol/mol");
    await expect.element(page.getByRole("group", { name: /A1c units/i })).not.toBeInTheDocument();
  });

  it("submits the entered unit to the backend and clears drafts when units change", async () => {
    await expect.element(page.getByTestId("lab-marker").first()).toBeVisible();
    await page.getByLabelText("Result (%)").fill("7");
    applyPreferences({ a1cUnits: "mmol/mol" });
    await expect.element(page.getByLabelText("Result (mmol/mol)")).toHaveValue(null);
    await page.getByLabelText("Date of blood draw").fill("2025-02-01");
    await page.getByLabelText("Result (mmol/mol)").fill("53");
    await page.getByRole("button", { name: "Add lab result" }).click();
    expect(createLab).toHaveBeenCalledWith(
      expect.objectContaining({ value: 53, unit: "mmol/mol" })
    );
  });

  it("does not extend the estimate line to a lab result before glucose history", async () => {
    await expect.element(page.getByTestId("lab-marker").first()).toBeVisible();
    const beforeHistory = () =>
      page
        .getByTestId("lab-marker")
        .elements()
        .find((marker) =>
          marker.querySelector("title")?.textContent?.includes("Before glucose history")
        ) as SVGPolygonElement | undefined;
    await expect.poll(beforeHistory).toBeDefined();
    const beforeHistoryMarker = beforeHistory()!;

    const line = (await page.getByTestId("ehba1c-line").elements())[0] as SVGPathElement;
    const lineStart = line.getPointAtLength(0);
    const matrix = line.getScreenCTM();
    if (!matrix) throw new Error("eHbA1c curve is not positioned in the chart");
    const screenLineStart = new DOMPoint(lineStart.x, lineStart.y).matrixTransform(matrix);
    const markerBounds = beforeHistoryMarker.getBoundingClientRect();
    const chart = page.getByTestId("ehba1c-chart");
    const chartBounds = chart.element().getBoundingClientRect();

    expect(screenLineStart.x).toBeGreaterThan(markerBounds.right);
    expect(markerBounds.x + markerBounds.width / 2).toBeGreaterThan(chartBounds.left);
    await userEvent.hover(chart, {
      position: {
        x: markerBounds.x - chartBounds.x + markerBounds.width / 2,
        y: markerBounds.y - chartBounds.y + markerBounds.height / 2,
      },
    });
    await expect
      .element(page.getByTestId("ehba1c-tooltip"))
      .toMatchTextContent("Before glucose history");
  });
});

describe("eHbA1c answers sent with the document", () => {
  const send = (answers: Record<string, unknown>) => {
    appPage.data.opening = {
      servedAt: Date.now(),
      answers: Object.fromEntries(
        Object.entries(answers).map(([name, answer]) => [openingKey(name), Promise.resolve(answer)])
      ),
    };
  };

  beforeEach(() => {
    asked.mockClear();
    createLab.mockClear();
    applyPreferences({ a1cName: "HbA1c", a1cUnits: "percent" });
    return () => {
      delete appPage.data.opening;
    };
  });

  it("are drawn without asking again, until a lab result is added", async () => {
    send({
      getAvailableYears: { years: [2025] },
      getLabResults: labResults.slice(0, 1),
      getEHbA1cTimelines: [timeline],
    });
    await render(EHbA1cPage, {});

    await expect.element(page.getByTestId("ehba1c-line")).toBeVisible();
    await expect.poll(() => page.getByTestId("lab-marker").elements()).toHaveLength(1);
    expect(asked).not.toHaveBeenCalled();

    await page.getByLabelText("Date of blood draw").fill("2025-01-04");
    await page.getByLabelText("Result (%)").fill("6.8");
    await page.getByRole("button", { name: "Add lab result" }).click();

    await expect
      .poll(() => page.getByTestId("lab-marker").elements())
      .toHaveLength(labResults.length);
    expect(asked.mock.calls).toEqual([["labs"]]);
  });

  it.each([
    [
      "getEHbA1cTimelines",
      [
        ["timeline", { year: 2025 }],
        ["timeline", { year: 2024 }],
      ],
    ],
    ["getLabResults", [["labs"]]],
    ["getAvailableYears", [["years"]]],
  ])("are asked for where the server could not read %s", async (failed, expected) => {
    send({
      getAvailableYears: { years: [2025, 2024] },
      getLabResults: labResults,
      getEHbA1cTimelines: [timeline],
      [failed]: null,
    });
    await render(EHbA1cPage, {});

    await expect.element(page.getByTestId("ehba1c-line")).toBeVisible();
    await expect
      .poll(() => page.getByTestId("lab-marker").elements())
      .toHaveLength(labResults.length);
    expect(asked.mock.calls).toEqual(expected);
  });

  it("do not replace a lab result added before they came", async () => {
    let arrive: (results: typeof labResults) => void = () => {};
    send({
      getAvailableYears: { years: [2025] },
      getLabResults: new Promise<typeof labResults>((resolve) => (arrive = resolve)),
      getEHbA1cTimelines: [timeline],
    });
    await render(EHbA1cPage, {});
    await page.getByLabelText("Date of blood draw").fill("2025-01-04");
    await page.getByLabelText("Result (%)").fill("6.8");
    await page.getByRole("button", { name: "Add lab result" }).click();
    await expect.poll(() => asked.mock.calls).toEqual([["labs"]]);
    await expect.element(page.getByLabelText("Date of blood draw")).toHaveValue("");

    arrive(labResults.slice(0, 1));

    await expect.element(page.getByTestId("ehba1c-line")).toBeVisible();
    await expect
      .poll(() => page.getByTestId("lab-marker").elements())
      .toHaveLength(labResults.length);
  });
});

describe("eHbA1c lab results when the list cannot be read again after a save", () => {
  it("are still the ones the document brings", async () => {
    asked.mockClear();
    applyPreferences({ a1cName: "HbA1c", a1cUnits: "percent" });
    let arrive: (results: typeof labResults) => void = () => {};
    appPage.data.opening = {
      servedAt: Date.now(),
      answers: {
        [openingKey("getAvailableYears")]: Promise.resolve({ years: [2025] }),
        [openingKey("getLabResults")]: new Promise((resolve) => (arrive = resolve)),
        [openingKey("getEHbA1cTimelines")]: Promise.resolve([timeline]),
      },
    };
    onTestFinished(() => {
      delete appPage.data.opening;
    });
    await render(EHbA1cPage, {});
    asked.mockImplementationOnce(() => {
      throw new Error("down");
    });
    await page.getByLabelText("Date of blood draw").fill("2025-01-04");
    await page.getByLabelText("Result (%)").fill("6.8");
    await page.getByRole("button", { name: "Add lab result" }).click();
    await expect.poll(() => asked.mock.calls).toEqual([["labs"]]);

    arrive(labResults);

    await expect
      .poll(() => page.getByTestId("lab-marker").elements())
      .toHaveLength(labResults.length);
  });
});

describe("eHbA1c lab tooltip on a dense timeline", () => {
  const sparseLength = timelinePoints.length;

  beforeEach(async () => {
    for (let day = 6; day <= 95; day++) {
      const date = new Date(Date.UTC(2025, 0, day));
      timelinePoints.push({
        date: date.toISOString().slice(0, 10),
        estimatedA1cPercent: 6.3,
        a1cDisplay: { percent: 6.3, mmolMol: 45.35535 },
        weightedAverageGlucoseMgdl: 180,
        readingCount: 100,
        daysWithData: 30,
      });
    }
    applyPreferences({ a1cName: "HbA1c", a1cUnits: "percent" });
    await render(EHbA1cPage, {});
    return () => {
      timelinePoints.length = sparseLength;
    };
  });

  it("shows a lab result only when the pointer is close to its marker", async () => {
    await expect.element(page.getByTestId("lab-marker").first()).toBeVisible();
    const chart = page.getByTestId("ehba1c-chart");
    const chartBounds = ((await chart.elements())[0] as HTMLElement).getBoundingClientRect();
    const markers = (await page.getByTestId("lab-marker").elements()) as SVGPolygonElement[];
    const center = (marker: SVGPolygonElement) => {
      const bounds = marker.getBoundingClientRect();
      return {
        x: bounds.x + bounds.width / 2 - chartBounds.x,
        y: bounds.y + bounds.height / 2 - chartBounds.y,
      };
    };
    const dayWidth = (center(markers[1]).x - center(markers[0]).x) / 2;
    expect(dayWidth).toBeLessThan(9);
    const tooltip = page.getByTestId("ehba1c-tooltip");
    const tooltipText = async () => (await tooltip.elements())[0].textContent ?? "";

    const marker = center(markers[1]);
    await userEvent.hover(chart, { position: { x: marker.x + 10, y: marker.y } });
    await expect.element(tooltip).toBeVisible();
    expect(await tooltipText()).toContain("Same-day lab test");

    // Two days to the side, the tooltip reads that day's estimate rather than the lab draw.
    await userEvent.hover(chart, { position: { x: marker.x + 2 * dayWidth + 10, y: marker.y } });
    await expect.poll(tooltipText).not.toContain("Lab result");

    // Low in the chart, by the date axis, the lab draw above does not take over.
    await userEvent.hover(chart, { position: { x: marker.x + 4, y: chartBounds.height - 24 } });
    await expect.poll(tooltipText).not.toContain("Lab result");

    // On the lab draw's own day but far from its marker, the tooltip shows only the estimate.
    await userEvent.hover(chart, { position: { x: marker.x, y: marker.y } });
    await expect.poll(tooltipText).toContain("Same-day lab test");
    await userEvent.hover(chart, { position: { x: marker.x, y: chartBounds.height - 24 } });
    await expect.poll(tooltipText).not.toContain("Lab result");
  });
});

describe("lab result day", () => {
  async function viewFrom(timeZone: string) {
    await cdp().send("Emulation.setTimezoneOverride", { timezoneId: timeZone });
    resetLocalTimeZone();
  }

  const longDate = (year: number, month: number, day: number) =>
    new Intl.DateTimeFormat(formatLocale(), {
      timeZone: "UTC",
      weekday: "long",
      year: "numeric",
      month: "long",
      day: "numeric",
    }).format(Date.UTC(year, month - 1, day));

  beforeEach(() => {
    createdLabResults.length = 0;
    createLab.mockClear();
    createLab.mockImplementation(((request: { measuredAt: string; value: number }) => {
      createdLabResults.push({
        id: "lab-result-new",
        measuredAt: request.measuredAt,
        valuePercent: request.value,
        a1cDisplay: { percent: request.value, mmolMol: 0 },
        note: "Entered lab test",
      });
    }) as () => undefined);
    applyPreferences({ a1cName: "HbA1c", a1cUnits: "percent" });
  });

  afterEach(async () => {
    await cdp().send("Emulation.setTimezoneOverride", { timezoneId: "" });
    resetLocalTimeZone();
  });

  it.each(["America/Toronto", "Pacific/Auckland"])(
    "shows the day entered, and the day the server stored, for a viewer in %s",
    async (timeZone) => {
      await viewFrom(timeZone);
      await render(EHbA1cPage, {});
      await expect.element(page.getByTestId("lab-marker").first()).toBeVisible();
      await expect.element(page.getByText(longDate(2025, 1, 3), { exact: true })).toBeVisible();

      await page.getByLabelText("Date of blood draw").fill("2025-01-04");
      await page.getByLabelText("Result (%)").fill("6.8");
      await page.getByRole("button", { name: "Add lab result" }).click();

      expect(createLab).toHaveBeenCalledWith(expect.objectContaining({ measuredAt: "2025-01-04" }));
      await expect.element(page.getByText(longDate(2025, 1, 4), { exact: true })).toBeVisible();
      await expect
        .poll(() =>
          page
            .getByTestId("lab-marker")
            .elements()
            .map((marker) => marker.querySelector("title")?.textContent ?? "")
        )
        .toContainEqual(expect.stringContaining(longDate(2025, 1, 4)));
    }
  );
});

describe("lab values outside the estimate range", () => {
  it("keeps high and low lab markers inside the plot and hoverable", async () => {
    const originals = labResults.map((result) => result.a1cDisplay);
    labResults[0].a1cDisplay = { percent: 10, mmolMol: 85.8 };
    labResults[1].a1cDisplay = { percent: 3.5, mmolMol: 14.8 };
    try {
      applyPreferences({ a1cName: "HbA1c", a1cUnits: "percent" });
      await render(EHbA1cPage, {});
      await expect.element(page.getByTestId("lab-marker").first()).toBeVisible();
      const chart = page.getByTestId("ehba1c-chart");
      const chartBounds = chart.element().getBoundingClientRect();
      const markers = page
        .getByTestId("lab-marker")
        .elements()
        .map((marker) => marker.getBoundingClientRect());
      expect(markers.length).toBeGreaterThanOrEqual(2);
      for (const marker of markers) {
        expect(marker.top).toBeGreaterThan(chartBounds.top);
        expect(marker.bottom).toBeLessThan(chartBounds.bottom);
      }
      const high = markers.reduce((a, b) => (a.top < b.top ? a : b));
      await userEvent.hover(chart, {
        position: {
          x: high.x - chartBounds.x + high.width / 2,
          y: high.y - chartBounds.y + high.height / 2,
        },
      });
      await expect.element(page.getByTestId("ehba1c-tooltip")).toMatchTextContent("10.0");
    } finally {
      labResults.forEach((result, i) => (result.a1cDisplay = originals[i]));
    }
  });
});

describe("timeline periods and zones", () => {
  it("does not show an excluded estimate when hovering near the zoomed plot edge", async () => {
    labResults.push({ ...labResults[0], id: "late-lab", measuredAt: "2025-08-31" });
    try {
      applyPreferences({ a1cName: "HbA1c", a1cUnits: "percent" });
      await render(EHbA1cPage, {});
      await page.getByRole("button", { name: "6 months", exact: true }).click();
      const chart = page.getByTestId("ehba1c-chart");
      const plotLeft = page
        .getByTestId("ehba1c-boundary")
        .first()
        .element()
        .getBoundingClientRect().left;
      const chartLeft = chart.element().getBoundingClientRect().left;
      await userEvent.hover(chart, { position: { x: plotLeft - chartLeft + 1, y: 160 } });
      await expect.element(page.getByTestId("ehba1c-tooltip")).not.toBeInTheDocument();
      await expect.element(page.getByTestId("ehba1c-line")).toBeInTheDocument();
    } finally {
      labResults.pop();
    }
  });

  it("does not snap to a hidden lab just outside the selected period", async () => {
    timelinePoints.push({ ...timelinePoints[1], date: "2025-02-28" });
    labResults.push(
      {
        ...labResults[1],
        id: "hidden-lab",
        measuredAt: "2025-02-27",
        a1cDisplay: timelinePoints[1].a1cDisplay,
        note: "Excluded edge lab",
      },
      { ...labResults[0], id: "late-lab", measuredAt: "2025-08-31" }
    );
    try {
      applyPreferences({ a1cName: "HbA1c", a1cUnits: "percent" });
      await render(EHbA1cPage, {});
      await page.getByRole("button", { name: "6 months", exact: true }).click();
      expect(page.getByTestId("lab-marker").elements()).toHaveLength(1);
      const line = page.getByTestId("ehba1c-line").element() as SVGPathElement;
      const end = line.getPointAtLength(line.getTotalLength());
      const matrix = line.getScreenCTM();
      if (!matrix) throw new Error("eHbA1c curve is not positioned in the chart");
      const point = new DOMPoint(end.x, end.y).matrixTransform(matrix);
      const chart = page.getByTestId("ehba1c-chart");
      const bounds = chart.element().getBoundingClientRect();
      await userEvent.hover(chart, {
        position: { x: point.x - bounds.x + 1, y: point.y - bounds.y },
      });
      await expect.element(page.getByTestId("ehba1c-tooltip")).toMatchTextContent("eHbA1c");
      await expect
        .element(page.getByTestId("ehba1c-tooltip"))
        .not.toMatchTextContent("Excluded edge lab");
    } finally {
      timelinePoints.pop();
      labResults.splice(-2);
    }
  });

  it("uses the latest lab date, clamps month ends, prints the period and resets the overview", async () => {
    labResults.push({ ...labResults[0], id: "late-lab", measuredAt: "2025-08-31" });
    try {
      applyPreferences({ a1cName: "HbA1c", a1cUnits: "percent" });
      await render(EHbA1cPage, {});
      await page.getByRole("button", { name: "6 months", exact: true }).click();
      const shown = page.getByText(`Showing ${formatLongDate(new Date(2025, 1, 28))}`, {
        exact: false,
      });
      await expect.element(shown).toBeVisible();
      await cdp().send("Emulation.setEmulatedMedia", { media: "print" });
      await expect.element(shown).toBeVisible();
      await expect.element(page.getByTestId("ehba1c-reset-zoom")).not.toBeVisible();
      await cdp().send("Emulation.setEmulatedMedia", { media: "screen" });
      await page.getByTestId("ehba1c-reset-zoom").click();
      await expect
        .element(page.getByRole("button", { name: "All", exact: true }))
        .toHaveAttribute("aria-pressed", "true");
      const overview = page.getByTestId("ehba1c-overview");
      const bounds = overview.element().getBoundingClientRect();
      await userEvent.dragAndDrop(overview, overview, {
        sourcePosition: { x: bounds.width / 3, y: bounds.height / 2 },
        targetPosition: { x: bounds.width * 0.75, y: bounds.height / 2 },
      });
      await expect.element(page.getByTestId("ehba1c-reset-zoom")).toBeVisible();
      await page.getByRole("button", { name: "All", exact: true }).click();
      await expect.element(page.getByTestId("ehba1c-reset-zoom")).not.toBeInTheDocument();
    } finally {
      await cdp().send("Emulation.setEmulatedMedia", { media: "screen" });
      labResults.pop();
    }
  });

  it("prints the period the chart shows, zoomed or not", async () => {
    labResults.push({ ...labResults[0], id: "late-lab", measuredAt: "2025-08-31" });
    try {
      applyPreferences({ a1cName: "HbA1c", a1cUnits: "percent" });
      await render(PrintHarness, { report: EHbA1cPage });
      await page.getByRole("button", { name: "6 months", exact: true }).click();
      await expect.element(page.getByTestId("ehba1c-reset-zoom")).toBeVisible();
      expect(printContexts.at(-1)!.meta.period).toEqual({ from: "2025-02-28", to: "2025-08-31" });
      await page.getByRole("button", { name: "All", exact: true }).click();
      expect(printContexts.at(-1)!.meta.period).toEqual({ from: "2024-12-30", to: "2025-08-31" });
    } finally {
      labResults.pop();
    }
  });

  const figures = () =>
    ["Highest:", "Lowest:"].map((name) =>
      page.getByText(name).element().textContent?.replace(/\s+/g, " ").trim()
    );
  const estimate = (date: string, percent: number) => ({
    ...timelinePoints[0],
    date,
    estimatedA1cPercent: percent,
    a1cDisplay: { percent, mmolMol: percent * 7 },
  });
  const figure = (name: string, percent: string, date: Date) =>
    `${name}: ${percent}% (${formatLongDate(date)})`;

  it("takes Highest and Lowest from the period shown, however it was picked and on paper", async () => {
    const sparseLength = timelinePoints.length;
    timelinePoints.push(
      estimate("2024-11-01", 7.9),
      estimate("2025-05-19", 7.5),
      estimate("2025-05-20", 6.8),
      estimate("2025-08-20", 6.6)
    );
    try {
      applyPreferences({ a1cName: "HbA1c", a1cUnits: "percent" });
      await render(EHbA1cPage, {});
      await expect.element(page.getByTestId("ehba1c-line")).toBeVisible();
      const all = [
        figure("Highest", "7.90", new Date(2024, 10, 1)),
        figure("Lowest", "5.90", new Date(2025, 0, 1)),
      ];
      const threeMonths = [
        figure("Highest", "6.80", new Date(2025, 4, 20)),
        figure("Lowest", "6.60", new Date(2025, 7, 20)),
      ];
      expect(figures()).toEqual(all);

      await page.getByRole("button", { name: "3 months", exact: true }).click();
      await expect.poll(figures).toEqual(threeMonths);
      await cdp().send("Emulation.setEmulatedMedia", { media: "print" });
      expect(figures()).toEqual(threeMonths);
      await expect.element(page.getByText("Highest:")).toBeVisible();
      await cdp().send("Emulation.setEmulatedMedia", { media: "screen" });

      await page.getByRole("button", { name: "All", exact: true }).click();
      await expect.poll(figures).toEqual(all);

      const overview = page.getByTestId("ehba1c-overview");
      const bounds = overview.element().getBoundingClientRect();
      await userEvent.dragAndDrop(overview, overview, {
        sourcePosition: { x: bounds.width / 3, y: bounds.height / 2 },
        targetPosition: { x: bounds.width * 0.75, y: bounds.height / 2 },
      });
      await expect
        .poll(figures)
        .toEqual([
          figure("Highest", "7.50", new Date(2025, 4, 19)),
          figure("Lowest", "6.80", new Date(2025, 4, 20)),
        ]);
    } finally {
      await cdp().send("Emulation.setEmulatedMedia", { media: "screen" });
      timelinePoints.length = sparseLength;
    }
  });

  const pressed = (name: string) => expect.element(page.getByRole("button", { name, exact: true }));
  const printedPeriod = () => printContexts.at(-1)!.meta.period;
  const drag = async (from: number, to: number) => {
    const overview = page.getByTestId("ehba1c-overview");
    const { width, height } = overview.element().getBoundingClientRect();
    // The strip's plot starts after the axis of the chart above it.
    const at = (part: number) => ({ x: 40 + (width - 48) * part, y: height / 2 });
    await userEvent.dragAndDrop(overview, overview, {
      sourcePosition: at(from),
      targetPosition: at(to),
    });
  };

  describe("with half a year of estimates", () => {
    const sparseLength = timelinePoints.length;
    const labLength = labResults.length;

    beforeEach(async () => {
      timelinePoints.push(estimate("2025-06-30", 6.5));
      createdLabResults.length = 0;
      applyPreferences({ a1cName: "HbA1c", a1cUnits: "percent" });
      return () => {
        timelinePoints.length = sparseLength;
        labResults.length = labLength;
        createdLabResults.length = 0;
        createLab.mockReset();
        removeLab.mockReset();
      };
    });

    it.each([
      { after: "", meanwhile: async () => {} },
      {
        after: " after a click on the strip",
        meanwhile: async () => {
          const overview = page.getByTestId("ehba1c-overview");
          const { width } = overview.element().getBoundingClientRect();
          await userEvent.click(overview, { position: { x: width * 0.75, y: 32 } });
        },
      },
    ])(
      "moves the picked months when a lab result becomes the last day$after",
      async ({ meanwhile }) => {
        createLab.mockImplementation((() => {
          createdLabResults.push({ ...labResults[0], id: "new-lab", measuredAt: "2025-07-02" });
        }) as () => undefined);
        await render(PrintHarness, { report: EHbA1cPage });
        await page.getByRole("button", { name: "3 months", exact: true }).click();
        expect(printedPeriod()).toEqual({ from: "2025-03-30", to: "2025-06-30" });
        await meanwhile();

        await page.getByLabelText("Date of blood draw").fill("2025-07-02");
        await page.getByLabelText("Result (%)").fill("6.8");
        await page.getByRole("button", { name: "Add lab result" }).click();

        await expect.poll(printedPeriod).toEqual({ from: "2025-04-02", to: "2025-07-02" });
        await pressed("3 months").toHaveAttribute("aria-pressed", "true");
        expect(page.getByTestId("lab-marker").elements()).toHaveLength(1);
      }
    );

    const deleteNewestLab = async () => {
      await page.getByRole("button", { name: "Delete lab result" }).first().click();
      await page.getByRole("button", { name: "Delete", exact: true }).click();
      await expect.poll(() => removeLab.mock.calls.length).toBe(1);
    };

    it("moves the picked months back when the lab result on the last day goes", async () => {
      labResults.push({ ...labResults[0], id: "late-lab", measuredAt: "2026-01-31" });
      removeLab.mockImplementation(() => {
        labResults.length = labLength;
        return undefined;
      });
      await render(PrintHarness, { report: EHbA1cPage });
      await page.getByRole("button", { name: "3 months", exact: true }).click();
      expect(printedPeriod()).toEqual({ from: "2025-10-31", to: "2026-01-31" });

      await deleteNewestLab();

      await expect.poll(printedPeriod).toEqual({ from: "2025-03-30", to: "2025-06-30" });
      await pressed("3 months").toHaveAttribute("aria-pressed", "true");
    });

    it("shows all again when the days of a dragged period are gone", async () => {
      labResults.push({ ...labResults[0], id: "late-lab", measuredAt: "2026-01-31" });
      removeLab.mockImplementation(() => {
        labResults.length = labLength;
        return undefined;
      });
      await render(PrintHarness, { report: EHbA1cPage });
      await expect.element(page.getByTestId("ehba1c-overview")).toBeVisible();
      await drag(0.7, 0.9);
      await expect.element(page.getByTestId("ehba1c-reset-zoom")).toBeVisible();

      await deleteNewestLab();

      await expect.poll(printedPeriod).toEqual({ from: "2024-12-30", to: "2025-06-30" });
      await pressed("All").toHaveAttribute("aria-pressed", "true");
    });

    it("shows all after a double-click on the strip, and takes the next drag", async () => {
      await render(PrintHarness, { report: EHbA1cPage });
      const overview = page.getByTestId("ehba1c-overview");
      await expect.element(overview).toBeVisible();
      await drag(0.4, 0.6);
      await expect.element(page.getByTestId("ehba1c-reset-zoom")).toBeVisible();
      await userEvent.dblClick(overview, { position: { x: 60, y: 32 } });
      await expect.element(page.getByTestId("ehba1c-reset-zoom")).not.toBeInTheDocument();
      await userEvent.dblClick(overview, { position: { x: 60, y: 32 } });

      await drag(0.4, 0.6);
      await expect.element(page.getByTestId("ehba1c-reset-zoom")).toBeVisible();
    });

    it("keeps the number of days when the period is moved", async () => {
      await render(PrintHarness, { report: EHbA1cPage });
      await expect.element(page.getByTestId("ehba1c-overview")).toBeVisible();
      await drag(0.4, 0.6);
      await expect.element(page.getByTestId("ehba1c-reset-zoom")).toBeVisible();
      const days = () => {
        const { from, to } = printedPeriod() as { from: string; to: string };
        return Math.round((Date.parse(to) - Date.parse(from)) / 86_400_000);
      };
      const before = days();
      const start = printedPeriod();
      for (const to of [0.513, 0.489, 0.512, 0.493, 0.517]) {
        await drag(0.5, to);
        expect(days()).toBe(before);
      }
      expect(printedPeriod()).not.toEqual(start);
    });
  });

  it("shows no Highest or Lowest for a period without an estimate", async () => {
    labResults.push({ ...labResults[0], id: "late-lab", measuredAt: "2025-08-31" });
    try {
      applyPreferences({ a1cName: "HbA1c", a1cUnits: "percent" });
      await render(EHbA1cPage, {});
      await expect.element(page.getByText("Highest:")).toBeVisible();
      await page.getByRole("button", { name: "3 months", exact: true }).click();
      await expect.element(page.getByText("Highest:")).not.toBeInTheDocument();
      await expect.element(page.getByText("Lowest:")).not.toBeInTheDocument();
      await expect.element(page.getByText("latest estimate")).toBeVisible();
    } finally {
      labResults.pop();
    }
  });

  it("prints the zone names beside the limits and in the key", async () => {
    try {
      applyPreferences({ a1cName: "HbA1c", a1cUnits: "percent" });
      await render(EHbA1cPage, {});
      await expect.element(page.getByTestId("ehba1c-line")).toBeVisible();
      await cdp().send("Emulation.setEmulatedMedia", { media: "print" });
      const printed = (testId: string) =>
        page
          .getByTestId(testId)
          .elements()
          .filter((element) => element.checkVisibility({ visibilityProperty: true }))
          .map((element) => element.textContent?.trim());
      expect(printed("ehba1c-boundary-below")).toEqual([
        expect.stringContaining("Non-diabetic range"),
        expect.stringContaining("Type 1 diabetes target"),
      ]);
      expect(printed("ehba1c-boundary-above")).toEqual([
        expect.stringContaining("Type 1 diabetes target"),
        expect.stringContaining("Elevated"),
      ]);
      expect(printed("ehba1c-zone-key")).toEqual([
        expect.stringContaining("Non-diabetic range"),
        expect.stringContaining("Type 1 diabetes target"),
        expect.stringContaining("Elevated"),
        expect.stringContaining("Very high"),
      ]);
      for (const rule of page.getByTestId("ehba1c-boundary").elements()) {
        expect(getComputedStyle(rule).strokeDasharray).not.toBe("none");
      }
    } finally {
      await cdp().send("Emulation.setEmulatedMedia", { media: "screen" });
    }
  });

  it.each(["percent", "mmol/mol"] as const)(
    "renders in-domain zone rules and hard gradient transitions in %s",
    async (units) => {
      applyPreferences({ a1cName: "HbA1c", a1cUnits: units });
      await render(EHbA1cPage, {});
      await expect.element(page.getByTestId("ehba1c-line")).toBeVisible();
      expect(page.getByTestId("ehba1c-boundary").elements()).toHaveLength(2);
      expect(page.getByTestId("ehba1c-boundary-above").elements()).toHaveLength(2);
      expect(page.getByTestId("ehba1c-boundary-below").elements()).toHaveLength(2);
      const stops = [
        ...page.getByTestId("ehba1c-chart").element().querySelectorAll("linearGradient stop"),
      ];
      // Each rule inside the plot is a hard color change: two stops at one offset, in two colors.
      const transitions = stops.filter((stop, i) => {
        if (i === 0) return false;
        const offset = Number(stop.getAttribute("offset"));
        const previous = stops[i - 1];
        return (
          offset > 0 &&
          offset < 1 &&
          Number(previous.getAttribute("offset")) === offset &&
          previous.getAttribute("stop-color") !== stop.getAttribute("stop-color")
        );
      });
      expect(transitions).toHaveLength(2);
      expect([...new Set(stops.map((stop) => stop.getAttribute("stop-color")))]).toEqual([
        "var(--ehba1c-zone-very-high)",
        "var(--ehba1c-zone-high)",
        "var(--ehba1c-zone-target)",
        "var(--ehba1c-zone-healthy)",
      ]);
    }
  );
});

describe("a list that is not read", () => {
  afterEach(() => {
    unread = undefined;
  });

  it("does not say that it is empty while it loads", async () => {
    unread = pendingQuery();
    await render(EHbA1cPage, {});

    await expect.element(page.getByRole("status", { name: "Loading" }).first()).toBeVisible();
    expect(page.getByText("No lab results added yet").elements()).toHaveLength(0);
  });

  it("says that it could not be read after a failure", async () => {
    unread = remoteQueryError(new Error("no answer"));
    await render(EHbA1cPage, {});

    await expect.element(page.getByTestId("ehba1c-line")).toBeVisible();
    await expect
      .element(page.getByText("Could not load the lab results. Reload the page to try again."))
      .toBeVisible();
    expect(page.getByText("No lab results added yet").elements()).toHaveLength(0);
  });
});
