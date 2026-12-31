import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { expect, it } from "vitest";
import Harness from "./DashboardOnPhoneHarness.test.svelte";

it("draws what the server drew first, and on a later page the window at once", async () => {
  await page.viewport(390, 844);
  const document = await render(Harness, { servedWide: true });
  await expect.element(page.getByText("first false, now true")).toBeVisible();
  await document.unmount();

  await render(Harness, { servedWide: true });
  await expect.element(page.getByText("first true, now true")).toBeVisible();

  await page.viewport(768, 844);
  await expect.element(page.getByText("first true, now false")).toBeVisible();
});
