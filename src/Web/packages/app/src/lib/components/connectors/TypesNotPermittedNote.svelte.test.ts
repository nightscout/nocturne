import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect } from "vitest";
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
        page.getByText("The token has no right to read your insulins. Nocturne does not copy them.")
      )
      .toBeVisible();
  });

  it("shows nothing for a connection that reads every type", async () => {
    const { container } = await render(TypesNotPermittedNote, { types: undefined });

    expect(container.textContent?.trim()).toBe("");
  });
});
