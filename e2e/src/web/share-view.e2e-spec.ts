import { postEntries, sgvSeries } from "../helpers/data.ts";
import { expect, test } from "./fixtures.ts";

test.describe("public share host", () => {
  test("renders the shared view to an anonymous visitor", async ({ page, seed }) => {
    const tenant = await seed();
    await postEntries(tenant.api, sgvSeries({ count: 24, valueAt: (i) => (i === 0 ? 163 : 120) }));
    const link = await tenant.api.ok<{ url: string }>("POST", "/api/v4/share/rotate");
    // The API reports links on https; the e2e stack serves plain http on the same host.
    const shareUrl = `http://${new URL(link.url).host}/`;

    const response = await page.goto(shareUrl);
    expect(response?.status()).toBe(200);
    await expect(page).toHaveURL(shareUrl);
    await expect(page.locator("body")).toContainText("163");
    expect(await page.context().cookies(shareUrl)).not.toContainEqual(expect.objectContaining({ name: ".Nocturne.AccessToken" }));
  });

  test("a disabled link no longer renders the data", async ({ page, seed }) => {
    const tenant = await seed();
    await postEntries(tenant.api, sgvSeries({ count: 6, valueAt: () => 171 }));
    const link = await tenant.api.ok<{ url: string }>("POST", "/api/v4/share/rotate");
    await tenant.api.ok("DELETE", "/api/v4/share");

    await page.goto(`http://${new URL(link.url).host}/`);
    await expect(page.locator("body")).not.toContainText("171");
  });

  test("never asks for therapy state, and the reports draw their glucose", async ({ page, seed }) => {
    const tenant = await seed();
    await postEntries(tenant.api, sgvSeries({ count: 288, valueAt: (i) => 110 + (i % 40) }));
    const link = await tenant.api.ok<{ url: string }>("POST", "/api/v4/share/rotate");
    const base = `http://${new URL(link.url).host}`;
    const therapyStateRequests: string[] = [];
    page.on("request", (request) => {
      if (request.url().includes("/api/v4/current-therapy-state")) therapyStateRequests.push(request.url());
    });

    await page.goto(`${base}/`);
    await expect(page.locator("body")).toContainText("110");
    await page.goto(`${base}/reports/agp?days=14`);
    await expect(page.getByTestId("agp-day").first()).toBeVisible();
    await page.goto(`${base}/calendar`);
    await expect(page.locator("body")).not.toContainText("Something went wrong");

    expect(therapyStateRequests).toEqual([]);
  });
});
