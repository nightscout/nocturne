import { test as base, expect, type Page } from "@playwright/test";
import { seedTenant, type SeedOptions, type Tenant } from "../helpers/tenant.ts";

/** Signs the page in through the tenant's dev login link and waits for the shell. */
export async function signIn(page: Page, tenant: Tenant): Promise<void> {
  await page.goto(tenant.loginLink);
  await expectDashboard(page, tenant.webUrl);
}

/** The page is the dashboard at `origin`, inside the shell that only a signed-in person gets. */
export async function expectDashboard(page: Page, origin: string): Promise<void> {
  await expect(page).toHaveURL(`${origin}/`);
  await expect(page.locator('[data-slot="sidebar-wrapper"]')).toBeVisible();
}

export const test = base.extend<{ seed: (opts?: SeedOptions) => Promise<Tenant> }>({
  // eslint-disable-next-line no-empty-pattern
  seed: async ({}, use) => {
    await use((opts) => seedTenant(opts));
  },
});

export { expect };
