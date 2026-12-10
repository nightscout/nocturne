import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it } from "vitest";
import SoundsPage from "./+page.svelte";

describe("alerts/sounds page", () => {
  it("shows the upload control, the custom sounds list and where they are kept", async () => {
    render(SoundsPage, {});

    await expect
      .element(page.getByRole("heading", { name: "Sounds" }))
      .toBeVisible();
    await expect
      .element(page.getByRole("button", { name: "Upload sound" }))
      .toBeVisible();
    await expect
      .element(page.getByText("Custom sounds", { exact: true }))
      .toBeVisible();
    await expect
      .element(page.getByText("Sounds stay in this browser."))
      .toBeVisible();
  });

  it("refuses a file over the size limit from the page", async () => {
    render(SoundsPage, {});

    await page.getByRole("button", { name: "Upload sound" }).click();
    await page.getByLabelText("Audio file").upload(
      new File([new Uint8Array(5 * 1024 * 1024 + 1)], "long.mp3", {
        type: "audio/mpeg",
      })
    );
    await page.getByRole("button", { name: "Upload", exact: true }).click();

    await expect
      .element(page.getByText("The file is larger than 5 MB"))
      .toBeVisible();
  });
});
