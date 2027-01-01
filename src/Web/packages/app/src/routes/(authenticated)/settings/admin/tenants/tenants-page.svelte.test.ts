import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { remoteCommand, remoteQuery, remoteQueryError } from "#lib/test-stubs/remote-resource.js";

const TENANT_ID = "00000000-0000-0000-0000-0000000000a1";
const OWNER_ID = "00000000-0000-0000-0000-0000000000b1";

const OTHER_ID = "00000000-0000-0000-0000-0000000000b2";

const mocks = vi.hoisted(() => ({
  setPlatformAdmin: vi.fn(),
  create: vi.fn(),
  getById: vi.fn(),
  invalidate: vi.fn(async (_key: string) => {}),
  capacity: {} as Record<string, unknown>,
}));

vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<typeof import("$app/navigation")>()),
  invalidate: mocks.invalidate,
}));

const UNOWNED_ID = "00000000-0000-0000-0000-0000000000a2";

let unreadable: unknown;

const tenantDetail = {
  id: TENANT_ID,
  displayName: "Rhys",
  slug: "rhys",
  isActive: true,
  members: [
    {
      subjectId: OWNER_ID,
      name: "Ada",
      isPlatformAdmin: true,
      isSystemSubject: false,
    },
    {
      subjectId: OTHER_ID,
      name: "Bob",
      isPlatformAdmin: true,
      isSystemSubject: false,
    },
  ],
};

vi.mock("#lib/api/generated/subjectAdmins.generated.remote.js", () => ({
  setPlatformAdmin: (arg: unknown) => remoteCommand(mocks.setPlatformAdmin)(arg),
}));

vi.mock("#lib/api/generated/tenants.generated.remote.js", () => ({
  getAll: () =>
    remoteQuery(() => [
      { ...tenantDetail, canManage: true },
      { id: UNOWNED_ID, displayName: "Mia", slug: "mia", isActive: true, canManage: false },
    ]),
  getById: (id: string) => {
    mocks.getById(id);
    return unreadable ?? remoteQuery(() => tenantDetail);
  },
  create: (arg: unknown) => remoteCommand(mocks.create)(arg),
  update: vi.fn(),
}));

vi.mock("#lib/api/generated/myTenants.generated.remote.js", () => ({
  validateSlug: () => remoteQuery(() => ({ isValid: true })),
}));

vi.mock("#lib/api/generated/platforms.generated.remote.js", () => ({
  getTransitionStatus: () => remoteQuery(() => ({ multitenancyEnabled: false })),
}));

vi.mock("#lib/api/generated/databaseCapacities.generated.remote.js", () => ({
  get: () => remoteQuery(() => mocks.capacity),
}));

import { page as pageState } from "$app/state";
import { SHELL_DATA_KEY } from "#lib/constants/shell-data.js";
import TenantsPage from "./+page.svelte";

const LAST_ADMIN_MESSAGE =
  "You cannot remove the last platform admin. Make another person a platform admin first.";

async function pickRhys() {
  await page.getByLabelText("Tenant", { exact: true }).click();
  await page.getByRole("option", { name: /Rhys/ }).click();
}

describe("tenants page: the members of a tenant", () => {
  beforeEach(() => {
    mocks.getById.mockClear();
  });

  afterEach(() => {
    unreadable = undefined;
  });

  it.each(["rhys", null])(
    "shows nobody until a tenant is picked, on host %s",
    async (tenantSlug) => {
      pageState.data = { user: { subjectId: OWNER_ID }, tenantSlug };
      await render(TenantsPage);

      await expect.element(page.getByText("Select a tenant", { exact: true })).toBeVisible();
      expect(mocks.getById).not.toHaveBeenCalled();
      expect(page.getByRole("switch").elements()).toHaveLength(0);

      await pickRhys();

      await expect.element(page.getByText("Ada")).toBeVisible();
      expect(mocks.getById).toHaveBeenCalledExactlyOnceWith(TENANT_ID);
    }
  );

  it("offers only the tenants the person owns, to pick and to edit", async () => {
    pageState.data = { user: { subjectId: OWNER_ID }, tenantSlug: "mia" };
    await render(TenantsPage);

    await expect.element(page.getByText("Mia", { exact: true })).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Edit Rhys" })).toBeVisible();
    expect(page.getByRole("button", { name: "Edit Mia" }).elements()).toHaveLength(0);

    await page.getByLabelText("Tenant", { exact: true }).click();
    await expect.element(page.getByRole("option", { name: /Rhys/ })).toBeVisible();
    expect(page.getByRole("option").elements()).toHaveLength(1);
  });

  it("says that the members could not be read", async () => {
    unreadable = remoteQueryError({ status: 500 });
    pageState.data = { user: { subjectId: OWNER_ID }, tenantSlug: "rhys" };
    await render(TenantsPage);

    await pickRhys();

    await expect
      .element(page.getByText("Could not load the members of this tenant."))
      .toBeVisible();
  });
});

describe("tenants page: a new tenant", () => {
  it("is made through the admin endpoint, which a host with no site serves", async () => {
    mocks.create.mockResolvedValue({});
    pageState.data = { user: { subjectId: OWNER_ID }, tenantSlug: null };
    await render(TenantsPage);

    await page.getByRole("button", { name: "Create tenant" }).click();
    await page.getByLabelText("Slug").fill("noor");
    await page.getByLabelText("Display name").fill("Noor");
    const create = page.getByRole("dialog").getByRole("button", { name: "Create tenant" });
    await expect.element(create).toBeEnabled();
    await create.click();

    await vi.waitFor(() =>
      expect(mocks.create).toHaveBeenCalledWith({ slug: "noor", displayName: "Noor" })
    );
  });
});

describe("tenants page: platform administrator switch", () => {
  beforeEach(() => {
    mocks.setPlatformAdmin.mockReset();
    mocks.invalidate.mockClear();
    pageState.data = { user: { subjectId: OWNER_ID }, tenantSlug: "rhys" };
  });

  async function revoke(name: string) {
    await page.getByRole("switch", { name: `Revoke platform admin from ${name}` }).click();
    await vi.waitFor(() => expect(mocks.setPlatformAdmin).toHaveBeenCalledTimes(1));
  }

  it("refreshes the shell data when the signed-in person removes their own platform admin role", async () => {
    mocks.setPlatformAdmin.mockResolvedValue(undefined);
    await render(TenantsPage);
    await pickRhys();

    await revoke("Ada");

    await vi.waitFor(() => expect(mocks.invalidate).toHaveBeenCalledWith(SHELL_DATA_KEY));
  });

  it("does not refresh the shell data when someone else loses the role", async () => {
    mocks.setPlatformAdmin.mockResolvedValue(undefined);
    await render(TenantsPage);
    await pickRhys();

    await revoke("Bob");

    await expect
      .element(page.getByRole("switch", { name: "Grant platform admin to Bob" }))
      .toBeVisible();
    expect(mocks.invalidate).not.toHaveBeenCalled();
  });

  it("does not refresh the shell data when the change is refused", async () => {
    mocks.setPlatformAdmin.mockRejectedValue({
      status: 409,
      body: { code: "last_platform_admin" },
    });
    await render(TenantsPage);
    await pickRhys();

    await revoke("Ada");

    await expect.element(page.getByText(LAST_ADMIN_MESSAGE)).toBeVisible();
    expect(mocks.invalidate).not.toHaveBeenCalled();
  });

  it("shows the page's own message when the last platform administrator is refused", async () => {
    mocks.setPlatformAdmin.mockRejectedValue({
      status: 409,
      body: {
        message: "Cannot demote the last platform admin. Promote another user first.",
        code: "last_platform_admin",
      },
    });
    await render(TenantsPage);
    await pickRhys();

    await page.getByRole("switch", { name: "Revoke platform admin from Ada" }).click();

    await vi.waitFor(() =>
      expect(mocks.setPlatformAdmin).toHaveBeenCalledWith({
        id: OWNER_ID,
        request: { isPlatformAdmin: false },
      })
    );
    await expect.element(page.getByText(LAST_ADMIN_MESSAGE)).toBeVisible();
    await expect
      .element(page.getByRole("switch", { name: "Revoke platform admin from Ada" }))
      .toBeChecked();
  });

  it("does not show that message for another refusal", async () => {
    mocks.setPlatformAdmin.mockRejectedValue({
      status: 404,
      body: { message: "Not found" },
    });
    await render(TenantsPage);
    await pickRhys();

    await page.getByRole("switch", { name: "Revoke platform admin from Ada" }).click();

    await expect.element(page.getByText("Failed to update platform admin status.")).toBeVisible();
    expect(page.getByText(LAST_ADMIN_MESSAGE).elements()).toHaveLength(0);
  });
});

describe("tenants page: the room for a new tenant", () => {
  const GB = 1024 ** 3;

  beforeEach(() => {
    pageState.data = { user: { subjectId: OWNER_ID }, tenantSlug: "rhys" };
  });

  async function openDialog(disk: unknown) {
    mocks.capacity = {
      databaseSizeBytes: GB,
      tenantCount: 1,
      averageTenantBytes: GB,
      largestTenantBytes: GB,
      budgetBytes: 2 * GB,
      usedPercent: 50,
      disk,
    };
    await render(TenantsPage);
    await page.getByRole("button", { name: "Create tenant" }).click();
    return page.getByRole("dialog");
  }

  it("shows the used and the free space of the database disk, and what shares it", async () => {
    const dialog = await openDialog({
      totalBytes: 40 * GB,
      usedBytes: 30 * GB,
      freeBytes: 8 * GB,
      usedPercent: 79,
    });

    await expect.element(dialog.getByText("Free on the database disk")).toBeVisible();
    await expect.element(dialog.getByText("8.0 GB", { exact: true })).toBeVisible();
    await expect.element(dialog.getByText("30.0 GB (79%)")).toBeVisible();
    await expect
      .element(
        dialog.getByText("Everything on this disk shares the free space, not only Nocturne.")
      )
      .toBeVisible();
    await expect.element(dialog.getByText("50% of 2.0 GB")).not.toBeInTheDocument();
  });

  it("shows the configured size when the disk is not known", async () => {
    const dialog = await openDialog(undefined);

    await expect.element(dialog.getByText("50% of 2.0 GB")).toBeVisible();
    await expect.element(dialog.getByText("Free on the database disk")).not.toBeInTheDocument();
  });
});
