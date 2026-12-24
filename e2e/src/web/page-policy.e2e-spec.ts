import type { BrowserContext, Page } from "@playwright/test";
import { postEntries, sgvSeries } from "../helpers/data.ts";
import { env } from "../helpers/env.ts";
import { expect, signIn, test } from "./fixtures.ts";

interface Violation {
  page: string;
  directive: string;
  blocked: string;
  source: string;
}

/** Collects what the content security policy refuses in every page of `context`. */
async function recordViolations(context: BrowserContext): Promise<Violation[]> {
  const violations: Violation[] = [];
  await context.exposeFunction("recordViolation", (violation: Violation) => {
    violations.push(violation);
  });
  await context.addInitScript(() => {
    document.addEventListener("securitypolicyviolation", (event) => {
      (window as unknown as { recordViolation(violation: object): void }).recordViolation({
        page: location.pathname,
        directive: event.effectiveDirective,
        blocked: event.blockedURI,
        source: event.sourceFile,
      });
    });
  });
  return violations;
}

/** Opens a page as a new document and waits until what it loads after hydration has arrived too. */
async function open(page: Page, url: string): Promise<void> {
  const response = await page.goto(url);
  expect(response?.headers()["content-security-policy"]).toMatch(/script-src [^;]*'nonce-/);
  await expect(page.locator("html[data-hydrated]")).toBeAttached();
  await page.waitForLoadState("networkidle");
}

/** Adds an inline handler and an inline script to the page, as an injection would. */
async function injectScripts(page: Page): Promise<void> {
  await page.evaluate(() => {
    document.body.insertAdjacentHTML("beforeend", '<img src="data:," onerror="window.injectedRan = true">');
    const script = document.createElement("script");
    script.textContent = "window.injectedRan = true";
    document.body.append(script);
  });
}

test.describe("content security policy", () => {
  test("refuses nothing on the pages a member opens", async ({ page, context, seed }) => {
    const violations = await recordViolations(context);
    const tenant = await seed({ sampleData: true, sampleDataDays: 2 });

    await open(page, `${tenant.webUrl}/auth/login`);
    await signIn(page, tenant);
    for (const path of ["/", "/settings/connectors", "/settings/members", "/settings/account", "/reports/agp"]) {
      await open(page, `${tenant.webUrl}${path}`);
    }

    expect(violations).toEqual([]);
  });

  test("lets the translation editor read its catalogs from GitHub", async ({ page, context, seed }) => {
    const violations = await recordViolations(context);
    const tenant = await seed();
    await signIn(page, tenant);
    const catalogs: string[] = [];
    // The browser applies the policy before a request reaches this route, so a refused one is not listed.
    await context.route("https://raw.githubusercontent.com/**", async (route) => {
      catalogs.push(new URL(route.request().url()).pathname.split("/").at(-1)!);
      await route.fulfill({
        contentType: "text/plain",
        headers: { "access-control-allow-origin": "*" },
        body: 'msgid ""\nmsgstr ""\n\nmsgid "Glucose"\nmsgstr "Glucose"\n',
      });
    });

    await open(page, `${tenant.webUrl}/community/translations/de`);

    await expect.poll(() => catalogs.sort()).toEqual(["de.po", "en.po"]);
    expect(violations).toEqual([]);
  });

  test("refuses nothing on a clock face", async ({ page, context, seed }) => {
    const violations = await recordViolations(context);
    const tenant = await seed();
    await postEntries(tenant.api, sgvSeries({ count: 24, valueAt: () => 120 }));
    const face = await tenant.api.ok<{ id: string }>("POST", "/api/v4/clockfaces", { name: "Face" });

    await open(page, `${tenant.webUrl}/clock/${face.id}?embed=1`);

    await expect(page.locator("body")).toContainText("120");
    expect(violations).toEqual([]);
  });

  test("refuses nothing on a public share", async ({ page, context, seed }) => {
    const violations = await recordViolations(context);
    const tenant = await seed();
    await postEntries(tenant.api, sgvSeries({ count: 24, valueAt: () => 120 }));
    const link = await tenant.api.ok<{ url: string }>("POST", "/api/v4/share/rotate");

    await open(page, `http://${new URL(link.url).host}/`);

    expect(violations).toEqual([]);
  });

  test("protects the public year in review host, whose pages report nothing", async ({ page, context }) => {
    const violations = await recordViolations(context);
    const reports: string[] = [];
    page.on("request", (request) => {
      if (request.url().includes("/api/otel/")) reports.push(request.url());
    });

    // Links can be made only around the new year, so this is the page of a link that does not exist.
    const response = await page.goto(`http://wrapped.${env.baseDomain}/0123456789abcdef`);
    const policy = response?.headers()["content-security-policy"];
    expect(policy).toMatch(/script-src [^;]*'nonce-/);
    expect(policy).not.toContain("report-uri");
    await expect(page.locator("html[data-hydrated]")).toBeAttached();
    expect(violations).toEqual([]);

    await injectScripts(page);
    await expect.poll(() => violations.length).toBe(2);
    expect(await page.evaluate(() => "injectedRan" in window)).toBe(false);
    expect(reports).toEqual([]);
  });

  test("a page outside the shell starts none of the realtime store's reads", async ({ page, seed }) => {
    const tenant = await seed();
    await signIn(page, tenant);
    const initialReads = () => page.evaluate(() => "__nocturneInitialReads" in window);

    await open(page, `${tenant.webUrl}/people/wall`);
    expect(await initialReads()).toBe(false);
    await page.goto(`${tenant.webUrl}/people/teams/00000000-0000-0000-0000-000000000000`);
    expect(await initialReads()).toBe(false);
  });

  test("refuses and reports an injected script and handler", async ({ page, context, seed }) => {
    const violations = await recordViolations(context);
    const tenant = await seed();
    await open(page, `${tenant.webUrl}/auth/login`);

    const report = page.waitForResponse((response) => response.url().endsWith("/api/otel/errors"));
    await injectScripts(page);

    await expect
      .poll(() => violations.map(({ directive }) => directive).sort())
      .toEqual(["script-src-attr", "script-src-elem"]);
    expect((await report).status()).toBe(204);
    expect(await page.evaluate(() => "injectedRan" in window)).toBe(false);
  });
});
