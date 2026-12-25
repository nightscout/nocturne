import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it } from "vitest";
import ClinicalInsights from "./ClinicalInsights.svelte";

describe("ClinicalInsights", () => {
  it("says in words what kind of insight each card is, not only by its icon and colour", async () => {
    await render(ClinicalInsights, {
      analysis: {
        clinicalAssessment: {
          strengths: [
            {
              title: "Steady nights",
              description: "Overnight readings stayed level.",
              key: "steady_nights",
            },
          ],
          priorityAreas: [
            {
              title: "Morning highs",
              description: "Readings rose after breakfast.",
              key: "ReduceMorningHighs",
            },
          ],
        },
      },
    });

    await expect
      .element(page.getByRole("heading", { level: 4, name: /^Strength: / }))
      .toBeInTheDocument();
    await expect
      .element(page.getByRole("heading", { level: 4, name: /^Needs attention: / }))
      .toBeInTheDocument();
    expect(page.getByTestId("chart-summary").elements()).toHaveLength(0);
  });
});
