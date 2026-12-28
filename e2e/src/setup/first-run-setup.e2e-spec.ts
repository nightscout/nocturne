import { env } from "../helpers/env.ts";
import { uniqueSlug } from "../helpers/tenant.ts";
import { test as base } from "../helpers/virtual-authenticator.ts";
import { expect } from "../web/fixtures.ts";
import {
  ceremony,
  createAccount,
  expectDashboardOf,
  saveRecoveryCodes,
  signInWithPasskey,
  signOut,
} from "../web/passkey-flow.ts";
import { deleteSite } from "./sites.ts";

const test = base.extend<{ slug: string }>({
  // Setup is open only while no site has an owner. Deleting the site opens it for a retry, and
  // leaves the suites that follow a stack with no sites. The account stays, with its passkey and its
  // platform administrator right.
  // eslint-disable-next-line no-empty-pattern
  slug: async ({}, use) => {
    const slug = uniqueSlug("setup");
    await use(slug);
    await deleteSite(slug);
  },
});

test("the first owner sets up the instance and signs in with the passkey they made", async ({ page, slug }) => {
  test.setTimeout(120_000);
  // The setup wizard refuses plain http on any host but localhost itself.
  const origin = `https://nocturne.localhost:${env.webTlsPort}`;
  const person = { name: "Jamie Example", username: uniqueSlug("first") };

  await page.goto(`${origin}/setup`);
  await page.getByLabel("Slug").fill(slug);
  await page.getByLabel("Instance name").fill("Example instance");
  await page.getByRole("button", { name: "Continue", exact: true }).click();

  const { signedInBy } = await ceremony(
    page,
    { options: "setupOwnerOptions", complete: "setupOwnerComplete" },
    () => createAccount(page, person),
  );
  expect(signedInBy).toBe("complete");
  await expect(page.getByRole("heading", { name: "Account Created", exact: true })).toBeVisible();
  await saveRecoveryCodes(page, "Continue Setup");
  await page.getByRole("button", { name: "Exit setup", exact: true }).click();
  await expectDashboardOf(page, person.name, origin);

  await signOut(page, person.name, origin);
  await signInWithPasskey(page);
  await expectDashboardOf(page, person.name, origin);
});
