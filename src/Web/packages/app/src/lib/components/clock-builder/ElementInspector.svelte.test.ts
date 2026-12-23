import { describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import {
  type ChartOptionsDto,
  type ClockChartConfig,
  type ClockPartAccessDto,
} from "@nocturne/api-client";
import { servedChartOptions } from "#lib/test-fixtures/served-chart-options.js";
import ElementInspector from "./ElementInspector.svelte";

const served: ChartOptionsDto = servedChartOptions;

async function show(
  chartConfig: ClockChartConfig,
  options: ChartOptionsDto | null = served,
  parts: ClockPartAccessDto[] = []
) {
  const onUpdateElement = vi.fn();
  await render(ElementInspector, {
    element: { _id: "chart-1", type: "chart", hours: 3, chartConfig },
    trackerDefinitions: [],
    parts,
    options: options ?? undefined,
    onClose: () => {},
    onRemove: () => {},
    onUpdateElement,
    onUpdateStyle: () => {},
    onUpdateCustomStyle: () => {},
    onRemoveCustomStyle: () => {},
  });
  return onUpdateElement;
}

describe("ElementInspector: chart settings", () => {
  it("saves the line color mode with the rest of the chart config", async () => {
    const onUpdateElement = await show({ showBolus: true });

    await page.getByText("Continuous gradient").click();
    await page.getByRole("option", { name: "Threshold bands" }).click();

    expect(onUpdateElement).toHaveBeenCalledWith({
      chartConfig: { showBolus: true, lineColorMode: "threshold" },
    });
  });

  it("offers the line color only for a single color", async () => {
    await show({ lineColorMode: "threshold" });

    expect(page.getByLabelText("Single line color").elements()).toHaveLength(0);
  });

  it("saves the line color picked for a single color", async () => {
    const onUpdateElement = await show({
      lineColorMode: "single",
      lineColor: "#22c55e",
    });

    const picker = page.getByLabelText("Single line color").first().element();
    expect(picker).toBeInstanceOf(HTMLInputElement);
    if (!(picker instanceof HTMLInputElement)) return;
    picker.value = "#112233";
    picker.dispatchEvent(new Event("input", { bubbles: true }));

    expect(onUpdateElement).toHaveBeenCalledWith({
      chartConfig: { lineColorMode: "single", lineColor: "#112233" },
    });
  });

  it("offers the prediction settings only while predictions are drawn", async () => {
    await show({ showPredictions: false });

    expect(page.getByText("Prediction range").elements()).toHaveLength(0);
    expect(page.getByText("Prediction style").elements()).toHaveLength(0);
  });

  it("saves the prediction range and style", async () => {
    const onUpdateElement = await show({ showPredictions: true });

    await page.getByText("30 minutes").click();
    await page.getByRole("option", { name: "2 hours" }).click();
    expect(onUpdateElement).toHaveBeenLastCalledWith({
      chartConfig: { showPredictions: true, predictionMinutes: 120 },
    });

    await page.getByText("Cone", { exact: true }).click();
    await page.getByRole("option", { name: "Zero temp" }).click();
    expect(onUpdateElement).toHaveBeenLastCalledWith({
      chartConfig: { showPredictions: true, predictionDisplayMode: "zt" },
    });
  });

  it("offers every option of each select by its label", async () => {
    await show({ showPredictions: true });

    const labels = async (current: string) => {
      await page.getByText(current, { exact: true }).click();
      await expect.element(page.getByRole("option").first()).toBeVisible();
      const names = page
        .getByRole("option")
        .elements()
        .map((option) => option.textContent?.trim());
      await userEvent.keyboard("{Escape}");
      await vi.waitFor(() => expect(page.getByRole("option").elements()).toHaveLength(0));
      return names;
    };

    expect(await labels("30 minutes")).toEqual([
      "15 minutes",
      "30 minutes",
      "1 hour",
      "2 hours",
      "3 hours",
      "4 hours",
    ]);
    expect(await labels("Cone")).toEqual([
      "Cone",
      "Lines",
      "Main",
      "IOB",
      "Zero temp",
      "UAM",
      "COB",
    ]);
    expect(await labels("Continuous gradient")).toEqual([
      "Continuous gradient",
      "Threshold bands",
      "Single color",
    ]);
  });

  it("offers the values the server serves and no others", async () => {
    await show(
      { showPredictions: true },
      {
        ...served,
        hours: [2, 5],
        predictionMinutes: [45, 90],
      }
    );

    await page.getByText("3h", { exact: true }).click();
    expect(
      page
        .getByRole("option")
        .elements()
        .map((option) => option.textContent?.trim())
    ).toEqual(["2 hours", "5 hours"]);
    await userEvent.keyboard("{Escape}");
    await vi.waitFor(() => expect(page.getByRole("option").elements()).toHaveLength(0));

    await page.getByText("30 minutes").click();
    expect(
      page
        .getByRole("option")
        .elements()
        .map((option) => option.textContent?.trim())
    ).toEqual(["45 minutes", "90 minutes"]);
    await userEvent.keyboard("{Escape}");
    await vi.waitFor(() => expect(page.getByRole("option").elements()).toHaveLength(0));
  });

  it("offers nothing to pick, and names no default, until the server answers", async () => {
    await show({ showPredictions: true }, null);

    expect(page.getByText("30 minutes").elements()).toHaveLength(0);
    expect(page.getByText("Prediction range").elements()).toHaveLength(0);
    expect(page.getByText("3h", { exact: true }).elements()).toHaveLength(1);
  });

  it("shows the defaults the server serves for what the chart does not name", async () => {
    const element = {
      _id: "chart-1",
      type: "chart",
      chartConfig: { showPredictions: true },
    };
    await render(ElementInspector, {
      element,
      trackerDefinitions: [],
      parts: [{ type: "chart", feature: "showBolus" }],
      options: {
        ...served,
        defaultHours: 6,
        chartDefaults: {
          ...served.chartDefaults,
          showBolus: false,
          predictionMinutes: 120,
          lineColorMode: "threshold",
        },
      },
      onClose: () => {},
      onRemove: () => {},
      onUpdateElement: () => {},
      onUpdateStyle: () => {},
      onUpdateCustomStyle: () => {},
      onRemoveCustomStyle: () => {},
    });

    await expect.element(page.getByText("6h", { exact: true })).toBeVisible();
    await expect.element(page.getByText("2 hours", { exact: true })).toBeVisible();
    await expect.element(page.getByText("Threshold bands", { exact: true })).toBeVisible();
    await expect.element(page.getByRole("checkbox").first()).not.toBeChecked();
  });

  it("offers the chart features the server lists that the web knows, in its order, and the web-only alarms", async () => {
    await show({}, served, [
      { type: "chart", feature: "showTrackers" },
      { type: "chart", feature: "showSparkles" },
      { type: "chart", feature: "showBolus" },
      { type: "forecast" },
    ]);

    const labels = page
      .getByText(/Tracker markers|showSparkles|Bolus markers|IOB track|Alarms/)
      .elements()
      .map((element) => element.textContent?.trim());
    expect(labels).toEqual(["Tracker markers", "Bolus markers", "Alarms"]);
  });
});

async function showTracker(visibilityThreshold: string | undefined) {
  await render(ElementInspector, {
    element: { _id: "tracker-1", type: "tracker", visibilityThreshold },
    trackerDefinitions: [],
    parts: [],
    options: served,
    onClose: () => {},
    onRemove: () => {},
    onUpdateElement: () => {},
    onUpdateStyle: () => {},
    onUpdateCustomStyle: () => {},
    onRemoveCustomStyle: () => {},
  });
}

describe("ElementInspector: visibility threshold", () => {
  it("offers every level the server defines, Off included", async () => {
    await showTracker("Always");

    await page.getByText("Always show").click();
    const options = page
      .getByRole("option")
      .elements()
      .map((e) => e.textContent?.trim());
    expect(options).toEqual([
      "Never show",
      "Always show",
      "Info or higher",
      "Warning or higher",
      "Hazard or higher",
      "Urgent only",
    ]);
  });

  it("shows a stored lower-case level as that level", async () => {
    await showTracker("warn");

    await expect.element(page.getByText("Warning or higher")).toBeVisible();
  });

  it("shows a stored level in any letter case as that level", async () => {
    await showTracker("HAZARD");

    await expect.element(page.getByText("Hazard or higher")).toBeVisible();
  });

  it.each(["", "sometimes"])("shows %j as Always", async (stored) => {
    await showTracker(stored);

    await expect.element(page.getByText("Always show")).toBeVisible();
  });
});

describe("ElementInspector: an element saved smaller than its type allows", () => {
  it("shows the size it is drawn at and leaves the clock unchanged", async () => {
    const onUpdateElement = vi.fn();
    await render(ElementInspector, {
      element: { _id: "age-1", type: "age", size: 10 },
      trackerDefinitions: [],
      parts: [],
      options: served,
      onClose: () => {},
      onRemove: () => {},
      onUpdateElement,
      onUpdateStyle: () => {},
      onUpdateCustomStyle: () => {},
      onRemoveCustomStyle: () => {},
    });

    await expect
      .element(page.getByRole("slider", { name: "Size" }))
      .toHaveAttribute("aria-valuenow", "18");
    expect(onUpdateElement).not.toHaveBeenCalled();
  });
});
