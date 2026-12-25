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
    // The day tiles and the calendar are grouped by local day, so a tenant without a time zone has none.
    const patient = await tenant.api.ok<Record<string, unknown>>("GET", "/api/v4/patient-record");
    await tenant.api.ok("PUT", "/api/v4/patient-record", { ...patient, timezone: "UTC" });
    const link = await tenant.api.ok<{ url: string }>("POST", "/api/v4/share/rotate");
    // A new link shares glucose only. The host keeps its scopes for up to a minute, so grant before the first visit.
    await tenant.api.ok("PUT", "/api/v4/share/scopes", { scopes: ["glucose.read", "reports.read"] });
    const base = `http://${new URL(link.url).host}`;
    const therapyStateRequests: string[] = [];
    page.on("request", (request) => {
      if (request.url().includes("/api/v4/current-therapy-state")) therapyStateRequests.push(request.url());
    });

    // Read before the calendar mounts, so the switch does not depend on when the page hydrates.
    await page.addInitScript(() => localStorage.setItem("calendar-view-mode", "profile"));
    await page.goto(`${base}/`);
    await expect(page.locator("body")).toContainText("110");
    const sidebarChart = page.locator('[data-slot="sidebar-group-content"]').getByRole("link").first();
    await expect(sidebarChart.locator("path.lc-path.stroke-2.fill-none").first()).toBeVisible();
    await page.goto(`${base}/reports/agp?days=14`);
    // Around midnight the 24 hours fall on two days, and a day with one reading draws a line with no size.
    await expect(page.getByTestId("agp-day").locator("path.lc-area-line").filter({ visible: true }).first()).toBeVisible();
    await page.goto(`${base}/calendar`);
    // The calendar is not served the thresholds, so its days draw a plain line with no area away from a range.
    const calendarWeek = page.getByTestId("calendar-week");
    await expect(calendarWeek.locator("path.lc-path.stroke-2.fill-none").filter({ visible: true }).first()).toBeVisible();
    await expect(calendarWeek.locator("path.lc-area-line")).toHaveCount(0);
    await expect(page.locator("body")).not.toContainText("Something went wrong");

    expect(therapyStateRequests).toEqual([]);
  });
});
