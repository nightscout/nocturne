import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it } from "vitest";
import { GRIZone } from "@nocturne/api-client";
import GlycemicRiskIndexChart from "./GlycemicRiskIndexChart.svelte";

const gri = { score: 12, zone: GRIZone.A, hypoglycemiaComponent: 1, hyperglycemiaComponent: 5 };

describe("GlycemicRiskIndexChart", () => {
  it("marks an average that rests on readings past the range of the sensor", async () => {
    const { container } = await render(GlycemicRiskIndexChart, {
      gri,
      timeSeriesData: [
        {
          periodStart: "2026-08-01",
          gri,
          averageGlucoseMgdl: 200,
          outsideSensorRange: { belowPercent: 0, abovePercent: 9 },
        },
        { periodStart: "2026-09-01", gri: { ...gri, hyperglycemiaComponent: 30 } },
      ],
    });

    await expect.poll(() => container.querySelectorAll("circle").length).toBe(2);
    container
      .querySelector("circle")!
      .dispatchEvent(new PointerEvent("pointermove", { bubbles: true, clientX: 60, clientY: 60 }));

    await expect.element(page.getByText("≈200 mg/dL")).toBeInTheDocument();
    await expect.element(page.getByTestId("sensor-range-note")).toBeInTheDocument();
  });

  it("prints the hours the TDD of a period leaves out", async () => {
    const { container } = await render(GlycemicRiskIndexChart, {
      gri,
      timeSeriesData: [
        { periodStart: "2026-08-01", gri, totalDailyDose: 30, basalScheduleMissingHours: 12.5 },
        { periodStart: "2026-09-01", gri: { ...gri, hyperglycemiaComponent: 30 } },
      ],
    });

    await expect.poll(() => container.querySelectorAll("circle").length).toBe(2);
    container
      .querySelector("circle")!
      .dispatchEvent(new PointerEvent("pointermove", { bubbles: true, clientX: 60, clientY: 60 }));

    await expect.element(page.getByText("30.0 U")).toBeInTheDocument();
    await expect.element(page.getByText("Basal schedule missing for 12.5 h")).toBeInTheDocument();
  });
});
