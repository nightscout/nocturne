import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect } from "vitest";
import { AapsSettingsNotPermitted } from "@nocturne/api-client";
import TypesNotPermittedNote from "./TypesNotPermittedNote.svelte";

describe("TypesNotPermittedNote", () => {
  it("names each type the token has no right to read", async () => {
    await render(TypesNotPermittedNote, { types: ["HeartRate", "PatientInsulins"] });

    await expect
      .element(
        page.getByText(
          "The token has no right to read heart rate readings. Nocturne does not copy them."
        )
      )
      .toBeVisible();
    await expect
      .element(
        page.getByText("The token has no right to read insulins. Nocturne does not copy them.")
      )
      .toBeVisible();
  });

  it.each([
    [
      AapsSettingsNotPermitted.NoToken,
      /this connector has none/,
      /Add a new subject with the role\s+"readable"/,
    ],
    [
      AapsSettingsNotPermitted.TokenRefused,
      /does not accept the access token/,
      /replace the old access token/,
    ],
    [
      AapsSettingsNotPermitted.TokenLacksRight,
      /has no right to read the settings of AAPS 4/,
      /add the role "readable" to the subject/,
    ],
  ])(
    "says what is missing for %s, and the steps where they fit",
    async (aapsSettings, cause, steps) => {
      const { rerender } = await render(TypesNotPermittedNote, { types: [], aapsSettings });

      await expect.element(page.getByText(cause)).toBeVisible();
      await expect.element(page.getByText(/cannot show the AAPS setup/)).toBeVisible();
      expect(page.getByText(/Admin Tools/).elements()).toHaveLength(0);

      await rerender({ types: [], aapsSettings, showSteps: true });

      await expect.element(page.getByText(steps)).toBeVisible();
    }
  );

  it("shows nothing for a connection that reads every type", async () => {
    const { container } = await render(TypesNotPermittedNote, { types: undefined });

    expect(container.textContent?.trim()).toBe("");
  });
});
