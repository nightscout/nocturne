import type { BrowserContext, Page } from "@playwright/test";
import { postEntries, sgvSeries } from "../helpers/data.ts";
import { expect, signIn, test } from "./fixtures.ts";

interface Violation {
  page: string;
  directive: string;
  blocked: string;
  sample: string;
}

/** Collects what the content security policy refuses, or would refuse, in every page of `context`. */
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
        sample: event.sourceFile,
      });
    });
  });
  return violations;
}

/** Opens a page as a new document and waits until it is live. */
async function open(page: Page, url: string): Promise<void> {
  const response = await page.goto(url);
  expect(response?.headers()["content-security-policy-report-only"]).toMatch(/script-src [^;]*'nonce-/);
  await expect(page.locator("html[data-hydrated]")).toBeAttached();
}

test.describe("content security policy", () => {
  test("refuses no script of the pages a member opens", async ({ page, context, seed }) => {
    const violations = await recordViolations(context);
    const tenant = await seed({ sampleData: true, sampleDataDays: 2 });

    await open(page, `${tenant.webUrl}/auth/login`);
    await signIn(page, tenant);
    for (const path of ["/", "/settings/connectors", "/settings/members", "/settings/account", "/reports/agp"]) {
      await open(page, `${tenant.webUrl}${path}`);
    }

    expect(violations.filter(({ directive }) => directive.startsWith("script-src"))).toEqual([]);
  });

  test("refuses no script of a public share", async ({ page, context, seed }) => {
    const violations = await recordViolations(context);
    const tenant = await seed();
    await postEntries(tenant.api, sgvSeries({ count: 24, valueAt: () => 120 }));
    const link = await tenant.api.ok<{ url: string }>("POST", "/api/v4/share/rotate");

    await open(page, `http://${new URL(link.url).host}/`);

    expect(violations.filter(({ directive }) => directive.startsWith("script-src"))).toEqual([]);
  });

  test("is seen by this test when a page breaks it", async ({ page, context, seed }) => {
    const violations = await recordViolations(context);
    const tenant = await seed();
    await open(page, `${tenant.webUrl}/auth/login`);

    await page.evaluate(() => {
      document.body.insertAdjacentHTML("beforeend", '<img src="data:," onerror="void 0">');
    });

    await expect.poll(() => violations.map(({ directive }) => directive)).toContain("script-src-attr");
  });
});
