import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it } from "vitest";
import ClinicalInsights from "./ClinicalInsights.svelte";

describe("ClinicalInsights", () => {
  it("says in words what kind of insight each card is, not only by its icon and colour", async () => {
    render(ClinicalInsights, {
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
              key: "morning_highs",
            },
          ],
        },
      },
    });

    const kinds = page
      .getByTestId("chart-summary")
      .elements()
      .map((el) => el.textContent);
    expect(kinds).toContain("Strength");
    expect(kinds).toHaveLength(2);
  });
});
