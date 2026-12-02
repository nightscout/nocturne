import { beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { remoteCommand, remoteQuery } from "#lib/test-stubs/remote-resource.js";

const TENANT_ID = "00000000-0000-0000-0000-0000000000a1";
const OWNER_ID = "00000000-0000-0000-0000-0000000000b1";

const mocks = vi.hoisted(() => ({
  setPlatformAdmin: vi.fn(),
}));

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
  ],
};

vi.mock("#lib/api/generated/subjectAdmins.generated.remote.js", () => ({
  setPlatformAdmin: (arg: unknown) =>
    remoteCommand(mocks.setPlatformAdmin)(arg),
}));

vi.mock("#lib/api/generated/tenants.generated.remote.js", () => ({
  getAll: () => remoteQuery(() => [tenantDetail]),
  getById: () => remoteQuery(() => tenantDetail),
  update: vi.fn(),
}));

vi.mock("#lib/api/generated/myTenants.generated.remote.js", () => ({
  createTenant: vi.fn(),
  validateSlug: () => remoteQuery(() => ({ available: true })),
}));

vi.mock("#lib/api/generated/platforms.generated.remote.js", () => ({
  getTransitionStatus: () =>
    remoteQuery(() => ({ multitenancyEnabled: false })),
}));

vi.mock("#lib/api/generated/databaseCapacities.generated.remote.js", () => ({
  get: () => remoteQuery(() => ({})),
}));

vi.mock("../../current-tenant.remote", () => ({
  getCurrentTenantId: () => remoteQuery(() => TENANT_ID),
}));

import TenantsPage from "./+page.svelte";

const LAST_ADMIN_MESSAGE =
  "You cannot remove the last platform admin. Make another person a platform admin first.";

describe("tenants page: platform administrator switch", () => {
  beforeEach(() => {
    mocks.setPlatformAdmin.mockReset();
  });

  it("shows the page's own message when the last platform administrator is refused", async () => {
    mocks.setPlatformAdmin.mockRejectedValue({
      status: 409,
      body: {
        message:
          "Cannot demote the last platform admin. Promote another user first.",
        code: "last_platform_admin",
      },
    });
    render(TenantsPage);

    await page
      .getByRole("switch", { name: "Revoke platform admin from Ada" })
      .click();

    await vi.waitFor(() =>
      expect(mocks.setPlatformAdmin).toHaveBeenCalledWith({
        id: OWNER_ID,
        request: { isPlatformAdmin: false },
      })
    );
    await expect.element(page.getByText(LAST_ADMIN_MESSAGE)).toBeVisible();
    await expect
      .element(
        page.getByRole("switch", { name: "Revoke platform admin from Ada" })
      )
      .toBeChecked();
  });

  it("does not show that message for another refusal", async () => {
    mocks.setPlatformAdmin.mockRejectedValue({
      status: 404,
      body: { message: "Not found" },
    });
    render(TenantsPage);

    await page
      .getByRole("switch", { name: "Revoke platform admin from Ada" })
      .click();

    await expect
      .element(page.getByText("Failed to update platform admin status."))
      .toBeVisible();
    expect(page.getByText(LAST_ADMIN_MESSAGE).elements()).toHaveLength(0);
  });
});
