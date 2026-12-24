import { describe, expect, it } from "vitest";
import { page } from "vitest/browser";
import { render } from "vitest-browser-svelte";
import { MissingTherapySetting, NightNotJudgedReason } from "@nocturne/api-client";
import CompressionLowRunResult from "./CompressionLowRunResult.svelte";

describe("the result of a compression low run", () => {
  it("gives only the count when every low was checked", async () => {
    const { container } = await render(CompressionLowRunResult, {
      result: { totalSuggestionsCreated: 1, nightsProcessed: 3, notJudged: [] },
    });

    expect(container.textContent?.replace(/\s+/g, " ").trim()).toBe(
      "1 compression low found in 3 nights."
    );
  });

  it.each([
    [NightNotJudgedReason.DetectionOff, "1 night not checked: detection is off."],
    [
      NightNotJudgedReason.HasSuggestions,
      "1 night not checked again: it already has suggestions.",
    ],
    [NightNotJudgedReason.TooFewReadings, "1 night not checked: it has too few readings."],
  ])("says why a night was not checked: %s", async (reason, text) => {
    await render(CompressionLowRunResult, {
      result: {
        totalSuggestionsCreated: 0,
        nightsProcessed: 1,
        notJudged: [{ reason, nights: 1, missingSettings: [] }],
      },
    });

    await expect.element(page.getByText(text)).toBeVisible();
  });

  it("names every setting that a low could not be checked without", async () => {
    await render(CompressionLowRunResult, {
      result: {
        totalSuggestionsCreated: 0,
        nightsProcessed: 2,
        notJudged: [
          {
            reason: NightNotJudgedReason.MissingSettings,
            nights: 2,
            missingSettings: [MissingTherapySetting.CarbRatio, MissingTherapySetting.Sensitivity],
          },
        ],
      },
    });

    await expect
      .element(
        page.getByText(
          "2 nights have a low that could not be checked. No carb ratio; No insulin sensitivity."
        )
      )
      .toBeVisible();
  });
});
