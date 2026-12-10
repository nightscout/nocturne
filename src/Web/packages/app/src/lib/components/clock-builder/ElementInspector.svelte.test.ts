import { describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import type { ClockChartConfig } from "@nocturne/api-client";
import ElementInspector from "./ElementInspector.svelte";

function show(chartConfig: ClockChartConfig) {
  const onUpdateElement = vi.fn();
  render(ElementInspector, {
    element: { _id: "chart-1", type: "chart", hours: 3, chartConfig },
    trackerDefinitions: [],
    parts: [],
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
    const onUpdateElement = show({ showBolus: true });

    await page.getByText("Continuous gradient").click();
    await page.getByRole("option", { name: "Threshold bands" }).click();

    expect(onUpdateElement).toHaveBeenCalledWith({
      chartConfig: { showBolus: true, lineColorMode: "threshold" },
    });
  });

  it("offers the line color only for a single color", async () => {
    show({ lineColorMode: "threshold" });

    expect(page.getByLabelText("Line color").elements()).toHaveLength(0);
  });

  it("saves the line color picked for a single color", async () => {
    const onUpdateElement = show({
      lineColorMode: "single",
      lineColor: "#22c55e",
    });

    const picker = page.getByLabelText("Line color").first().element();
    expect(picker).toBeInstanceOf(HTMLInputElement);
    if (!(picker instanceof HTMLInputElement)) return;
    picker.value = "#112233";
    picker.dispatchEvent(new Event("input", { bubbles: true }));

    expect(onUpdateElement).toHaveBeenCalledWith({
      chartConfig: { lineColorMode: "single", lineColor: "#112233" },
    });
  });

  it("offers the prediction settings only while predictions are drawn", async () => {
    show({ showPredictions: false });

    expect(page.getByText("Prediction range").elements()).toHaveLength(0);
    expect(page.getByText("Prediction style").elements()).toHaveLength(0);
  });

  it("saves the prediction range and style", async () => {
    const onUpdateElement = show({ showPredictions: true });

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
    show({ showPredictions: true });

    const labels = async (current: string) => {
      await page.getByText(current, { exact: true }).click();
      await expect.element(page.getByRole("option").first()).toBeVisible();
      const names = page
        .getByRole("option")
        .elements()
        .map((option) => option.textContent?.trim());
      await userEvent.keyboard("{Escape}");
      await vi.waitFor(() =>
        expect(page.getByRole("option").elements()).toHaveLength(0)
      );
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
});
