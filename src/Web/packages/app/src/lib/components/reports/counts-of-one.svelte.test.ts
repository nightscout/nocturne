import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it } from "vitest";
import ChangeDetail from "#lib/components/therapy-timeline/ChangeDetail.svelte";
import GoogleHealthSyncProgress from "../../../routes/(authenticated)/settings/connectors/google-health/GoogleHealthSyncProgress.svelte";
import TreatmentSummary from "./TreatmentSummary.svelte";

describe("a count beside its noun", () => {
  it("words the readings on each side of a profile change", async () => {
    await render(ChangeDetail, {
      change: { profileName: "Default" },
      glucose: { before: { readings: 1, average: 120 }, after: { readings: 2, average: 120 } },
    });

    await expect.element(page.getByText("1 reading", { exact: true })).toBeVisible();
    await expect.element(page.getByText("2 readings", { exact: true })).toBeVisible();
  });

  it.each([
    [1, "0 of 1 data type read"],
    [3, "0 of 3 data types read"],
  ])("words %i data types of an import", async (syncTotalDataTypes, text) => {
    await render(GoogleHealthSyncProgress, {
      status: { syncTotalDataTypes, syncCompletedDataTypes: 0 },
    });

    await expect.element(page.getByText(text, { exact: true })).toBeVisible();
  });

  it.each([
    [1, "1 treatment event"],
    [2, "2 treatment events"],
  ])("words %i treatment events of a day", async (treatmentCount, text) => {
    await render(TreatmentSummary, {
      dailyDataPoints: [
        {
          date: "2026-03-01",
          treatmentSummary: { treatmentCount, totals: { food: { carbs: 10 } } },
        } as never,
      ],
    });

    await expect.element(page.getByText(text, { exact: true })).toBeVisible();
  });
});
