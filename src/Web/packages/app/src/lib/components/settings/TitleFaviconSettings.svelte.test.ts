import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, it, expect } from "vitest";
import TitleFaviconSettings from "./TitleFaviconSettings.svelte";

describe("TitleFaviconSettings", () => {
  beforeEach(() => {
    localStorage.clear();
  });

  it("renders the card title", async () => {
    await render(TitleFaviconSettings);

    await expect.element(page.getByText("Browser tab settings")).toBeVisible();
    await expect
      .element(page.getByText("Customize how glucose data appears in the browser tab"))
      .toBeVisible();
  });

  it("renders the master enable toggle", async () => {
    await render(TitleFaviconSettings);

    await expect.element(page.getByText("Enable dynamic title & favicon")).toBeVisible();
    await expect.element(page.getByText("Show glucose values in browser tab")).toBeVisible();
  });

  it("starts from the defaults when nothing is stored", async () => {
    await render(TitleFaviconSettings);

    const switches = page.getByRole("switch");
    await expect.element(switches.nth(0)).toBeChecked();
    await expect.element(switches.nth(1)).toBeChecked();
    await expect.element(switches.nth(2)).toBeChecked();
    await expect.element(switches.nth(3)).not.toBeChecked();
    await expect.element(switches.nth(4)).toBeChecked();
    await expect.element(switches.nth(5)).toBeChecked();
    await expect.element(switches.nth(6)).toBeChecked();
    await expect.element(switches.nth(7)).toBeChecked();
    await expect.element(page.getByLabelText("Custom prefix")).toHaveValue("Nocturne");
  });
});
