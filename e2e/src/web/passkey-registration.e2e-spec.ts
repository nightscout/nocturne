import { env } from "../helpers/env.ts";
import { instanceKeyHeaders } from "../helpers/instance-key.ts";
import { uniqueSlug, type Tenant } from "../helpers/tenant.ts";
import { test as base } from "../helpers/virtual-authenticator.ts";
import { expect, signIn } from "./fixtures.ts";
import {
  ceremony,
  chooseFromUserMenu,
  createAccount,
  expectDashboardOf,
  hasSession,
  saveRecoveryCodes,
  signInWithPasskey,
  signOut,
} from "./passkey-flow.ts";

async function setPlatformAdmin(tenant: Tenant, isPlatformAdmin: boolean): Promise<void> {
  const res = await tenant.anonymous.request(
    "PUT",
    `/api/v4/admin/subjects/${tenant.subjectId}/platform-admin`,
    { isPlatformAdmin },
    instanceKeyHeaders,
  );
  // The API refuses to remove the last administrator, which this owner is on a stack where setup
  // never ran.
  const keptAsLast = !isPlatformAdmin && res.status === 409;
  if (res.status !== 204 && !keptAsLast) throw new Error(`platform-admin -> HTTP ${res.status}: ${res.text.slice(0, 500)}`);
}

const test = base.extend<{ administrator: Tenant }>({
  /** The owner of a seeded site who is an administrator of the instance until the test ends. */
  administrator: async ({ seed }, use) => {
    const tenant = await seed();
    await setPlatformAdmin(tenant, true);
    await use(tenant);
    await setPlatformAdmin(tenant, false);
  },
});

async function viewerRoleId(tenant: Tenant): Promise<string> {
  const roles = await tenant.api.ok<{ id: string; slug: string }[]>("GET", "/api/v4/roles");
  const viewer = roles.find((role) => role.slug === "viewer");
  if (!viewer) throw new Error("the seeded tenant has no viewer role");
  return viewer.id;
}

test.describe("passkey registration", () => {
  test.setTimeout(120_000);

  test("an owner adds a passkey to their account and signs in with it", async ({ page, seed }) => {
    const tenant = await seed();
    await signIn(page, tenant);
    await chooseFromUserMenu(
      page,
      tenant.username,
      "Account",
      page.getByRole("button", { name: "Add passkey", exact: true }),
    );
    await expect(page).toHaveURL(`${tenant.webUrl}/settings/account`);

    const { signedInBy } = await ceremony(
      page,
      { options: "registerOptions", complete: "registerComplete" },
      async () => {
        await page.getByRole("button", { name: "Add passkey", exact: true }).click();
        const dialog = page.getByRole("dialog", { name: "Name your passkey" });
        await dialog.getByLabel("Label (optional)").fill("Kitchen tablet");
        await dialog.getByRole("button", { name: "Save", exact: true }).click();
      },
    );
    expect(signedInBy).toBe("neither");
    await expect(page.getByText("Kitchen tablet", { exact: true })).toBeVisible();

    await signOut(page, tenant.username, tenant.webUrl);
    await signInWithPasskey(page);
    // The seeded owner never had recovery codes, so the first sign-in of their own shows them.
    await expect(page.getByTestId("first-recovery-codes")).toBeVisible();
    await saveRecoveryCodes(page, "Continue");
    await expectDashboardOf(page, tenant.username, tenant.webUrl);

    await signOut(page, tenant.username, tenant.webUrl);
    await signInWithPasskey(page);
    await expectDashboardOf(page, tenant.username, tenant.webUrl);
  });

  test("a person joins from an invite link and signs in with the passkey they made", async ({ page, seed }) => {
    const tenant = await seed();
    const invite = await tenant.api.ok<{ token: string }>("POST", "/api/v4/member-invites", {
      roleIds: [await viewerRoleId(tenant)],
      maxUses: 1,
    });
    const person = { name: "Robin Example", username: uniqueSlug("member") };

    await page.goto(`${tenant.webUrl}/join?token=${encodeURIComponent(invite.token)}`);
    const { signedInBy } = await ceremony(
      page,
      { options: "inviteOptions", complete: "inviteComplete" },
      () => createAccount(page, person),
    );
    expect(signedInBy).toBe("complete");
    await expect(page.getByText("You are in", { exact: true })).toBeVisible();
    await saveRecoveryCodes(page, "Continue to Nocturne");
    await expectDashboardOf(page, person.name, tenant.webUrl);

    await signOut(page, person.name, tenant.webUrl);
    await signInWithPasskey(page);
    await expectDashboardOf(page, person.name, tenant.webUrl);
  });

  test("a person makes a site from a creation link and signs in to it with the passkey they made", async ({
    page,
    administrator,
  }) => {
    const created = await administrator.api.ok<{ url: string }>("POST", "/api/v4/admin/tenant-invites", {
      label: "Example link",
      maxUses: 1,
      expiresInDays: 1,
      confirmSubdomainChange: true,
    });
    const token = new URL(created.url).searchParams.get("token") ?? "";
    const apex = `http://${env.baseDomain}`;
    const slug = uniqueSlug("start");
    const person = { name: "Alex Example", username: uniqueSlug("maker") };

    await page.goto(`${apex}/start?token=${encodeURIComponent(token)}`);
    await page.getByRole("button", { name: "Start", exact: true }).click();
    await page.getByPlaceholder("name", { exact: true }).fill(slug);
    await page.getByLabel("Site name", { exact: true }).fill("Example site");
    await expect(page.getByText("This address is available.", { exact: true })).toBeVisible();
    await page.getByRole("button", { name: "Next", exact: true }).click();

    const { signedInBy } = await ceremony(
      page,
      { options: "tenantInviteOptions", complete: "tenantInviteComplete" },
      () => createAccount(page, person),
    );
    expect(signedInBy).toBe("complete");
    await saveRecoveryCodes(page, "Next");
    await expect(page.getByText(`https://${env.tenantHost(slug)}`, { exact: true })).toBeVisible();

    // "Go to my site" opens https on the port this stack serves plain http on, so the test opens the
    // site at its https address instead.
    const site = env.tenantSecureWebUrl(slug);
    await page.goto(`${site}/`);
    await signInWithPasskey(page);
    await expect(page).toHaveURL(`${site}/setup`);
    await page.getByRole("button", { name: "Exit setup", exact: true }).click();
    await expectDashboardOf(page, person.name, site);

    await signOut(page, person.name, site);
    await signInWithPasskey(page);
    await expectDashboardOf(page, person.name, site);
  });

  test("a person who asked for access signs in with their passkey once the owner approves", async ({ page, seed }) => {
    const tenant = await seed();
    const name = "Sam Example";

    await page.goto(`${tenant.webUrl}/auth/login`);
    await page.getByTestId("request-membership-link").click();
    const dialog = page.getByTestId("request-membership-dialog");
    await dialog.getByLabel("Your name").fill(name);
    await dialog.getByLabel("Message to the owner").fill("I help with the pump.");
    const request = await ceremony(
      page,
      { options: "accessRequestOptions", complete: "accessRequestComplete" },
      () => dialog.getByRole("button", { name: "Send request", exact: true }).click(),
    );
    expect(request.signedInBy).toBe("neither");
    await expect(dialog.getByText("Request sent", { exact: true })).toBeVisible();
    await dialog.getByRole("button", { name: "Close", exact: true }).first().click();
    await expect(dialog).toBeHidden();

    await page.getByTestId("passkey-sign-in").click();
    await expect(page.getByTestId("sign-in-card").getByRole("alert")).toBeVisible();
    expect(await hasSession(page, tenant.webUrl)).toBe(false);

    const requests = await tenant.api.ok<{ id: string; subjectName: string }[]>("GET", "/api/v4/membership-requests");
    expect(requests.map((r) => r.subjectName)).toEqual([name]);
    await tenant.api.ok("POST", `/api/v4/membership-requests/${requests[0]!.id}/approve`, {
      roleIds: [await viewerRoleId(tenant)],
    });

    await signInWithPasskey(page);
    await expect(page.getByTestId("first-recovery-codes")).toBeVisible();
    await saveRecoveryCodes(page, "Continue");
    await expectDashboardOf(page, name, tenant.webUrl);

    await signOut(page, name, tenant.webUrl);
    await signInWithPasskey(page);
    await expectDashboardOf(page, name, tenant.webUrl);
  });
});
