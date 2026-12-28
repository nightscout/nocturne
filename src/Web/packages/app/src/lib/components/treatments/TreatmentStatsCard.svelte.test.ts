import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { expect, it } from "vitest";
import TreatmentStatsCard from "./TreatmentStatsCard.svelte";

it("shows the boluses of a day apart from the insulin of a bolus", async () => {
  await render(TreatmentStatsCard, {
    treatmentSummary: { bolusCount: 42, dailyBoluses: 6, averagePerBolus: 3 },
    counts: { all: 42, bolus: 42 },
  });

  await expect.element(page.getByText(/^42 boluses · 6\.0\/day · 3\.00?U avg$/)).toBeVisible();
});
