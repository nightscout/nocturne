import { expect, test } from "@playwright/test";

test("/connect/rockit shows the instance URL without authentication", async ({ page }) => {
  const response = await page.goto("/connect/rockit");
  expect(response?.status()).toBe(200);
  await expect(page).toHaveURL(/\/connect\/rockit$/);
  await expect(page.locator("code").first()).toContainText("http");
});
