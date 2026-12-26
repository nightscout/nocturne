import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { remoteCommand, remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { OidcProviderType } from "@nocturne/api-client";

const mocks = vi.hoisted(() => ({
  update: vi.fn(),
  disable: vi.fn(),
  enable: vi.fn(),
  remove: vi.fn(),
  loads: vi.fn(),
}));

const provider = {
  id: "11111111-1111-1111-1111-111111111111",
  name: "Google",
  providerType: OidcProviderType.Oidc,
  issuerUrl: "https://accounts.example.org",
  clientId: "client",
  isEnabled: true,
  scopes: ["openid"],
  defaultRoles: ["readable"],
  displayOrder: 0,
};

vi.mock("#lib/api/generated/oidcProviderAdmins.generated.remote.js", () => ({
  getConfigManaged: () => remoteQuery(() => ({ isConfigManaged: false })),
  getAll: () =>
    remoteQuery(() => {
      mocks.loads();
      return [provider];
    }),
  update: (arg: unknown) => remoteCommand(mocks.update)(arg),
  disable: (arg: unknown) => remoteCommand(mocks.disable)(arg),
  enable: (arg: unknown) => remoteCommand(mocks.enable)(arg),
  remove: (arg: unknown) => remoteCommand(mocks.remove)(arg),
}));

vi.mock("#lib/api/generated/roles.generated.remote.js", () => ({
  getRoles: () => remoteQuery(() => []),
}));

vi.mock("#lib/api/generated/platformSettings.generated.remote.js", () => ({
  getAll: () => remoteQuery(() => []),
  upsert: vi.fn(),
  remove: vi.fn(),
}));

vi.mock("#lib/api/generated/jobLedgers.generated.remote.js", () => ({
  list: () => remoteQuery(() => ({ rows: [], capped: false })),
}));

import AdminPage from "./+page.svelte";

/** Answers the question on the screen, by the name of its button. */
const answer = (name: string) =>
  page.getByRole("alertdialog").getByRole("button", { name }).click();

describe("administration page: editing an identity provider", () => {
  beforeEach(() => {
    mocks.update.mockReset();
    mocks.disable.mockReset();
  });

  afterEach(() => {
    vi.restoreAllMocks();
  });

  async function switchOffAndSave() {
    await render(AdminPage);

    await page.getByRole("button", { name: "Edit" }).click();
    await page.getByLabelText("Enabled", { exact: true }).click();
    await page.getByRole("button", { name: "Save changes" }).click();
  }

  it("saves a plain edit through update without the override", async () => {
    mocks.update.mockResolvedValue(provider);
    await switchOffAndSave();

    await vi.waitFor(() => expect(mocks.update).toHaveBeenCalledTimes(1));
    expect(mocks.update).toHaveBeenCalledWith({
      id: provider.id,
      request: expect.objectContaining({ name: "Google", isEnabled: false }),
      force: false,
    });
    expect(mocks.disable).not.toHaveBeenCalled();
    await expect
      .element(page.getByRole("button", { name: "Save changes" }))
      .not.toBeInTheDocument();
  });

  it("repeats a refused edit through update with force and the enabled state the form set", async () => {
    mocks.update
      .mockRejectedValueOnce({
        status: 409,
        body: { message: "Members would be locked out.", code: "would_lock_out_users" },
      })
      .mockResolvedValueOnce(provider);
    await switchOffAndSave();
    await answer("Continue");

    await vi.waitFor(() => expect(mocks.update).toHaveBeenCalledTimes(2));
    expect(mocks.update).toHaveBeenNthCalledWith(2, {
      id: provider.id,
      request: expect.objectContaining({ isEnabled: false }),
      force: true,
    });
    expect(mocks.disable).not.toHaveBeenCalled();
  });

  it("does not force the edit when the person declines the override", async () => {
    mocks.update.mockRejectedValueOnce({
      status: 409,
      body: { message: "Members would be locked out.", code: "would_lock_out_users" },
    });
    await switchOffAndSave();

    await answer("Cancel");
    await expect.element(page.getByRole("alertdialog")).not.toBeInTheDocument();
    expect(mocks.update).toHaveBeenCalledTimes(1);
    expect(mocks.update).toHaveBeenCalledWith(expect.objectContaining({ force: false }));
    expect(mocks.disable).not.toHaveBeenCalled();
  });

  it("keeps the dialog open with the edit and says it was not saved when the override is declined", async () => {
    mocks.update.mockRejectedValueOnce({
      status: 409,
      body: { message: "Members would be locked out.", code: "would_lock_out_users" },
    });
    await render(AdminPage);

    await page.getByRole("button", { name: "Edit" }).click();
    await page.getByLabelText("Name").fill("Google renamed");
    await page.getByLabelText("Enabled", { exact: true }).click();
    await page.getByRole("button", { name: "Save changes" }).click();
    await answer("Cancel");

    await expect
      .element(
        page.getByText("Nocturne did not save the provider. Your changes are still in this form.")
      )
      .toBeVisible();
    await expect.element(page.getByRole("button", { name: "Save changes" })).toBeVisible();
    await expect.element(page.getByLabelText("Enabled", { exact: true })).not.toBeChecked();
    await expect.element(page.getByLabelText("Name")).toHaveValue("Google renamed");
  });
});

describe("administration page: an identity provider action that does not go through", () => {
  const lockedOut = {
    status: 409,
    body: { message: "Members would be locked out.", code: "would_lock_out_users" },
  };

  beforeEach(() => {
    for (const mock of [mocks.disable, mocks.enable, mocks.remove, mocks.loads]) mock.mockReset();
  });

  afterEach(() => {
    vi.restoreAllMocks();
  });

  async function expectProviderStillListed() {
    await expect.element(page.getByText("Google", { exact: true })).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Edit" })).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Disable" })).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Delete" })).toBeVisible();
  }

  it("shows a failed Delete beside the list", async () => {
    mocks.remove.mockRejectedValue({ status: 500, body: { message: "boom" } });
    await render(AdminPage);
    await expectProviderStillListed();
    const loadsBefore = mocks.loads.mock.calls.length;

    await page.getByRole("button", { name: "Delete" }).click();
    await answer("Delete");

    await expect.element(page.getByText("Failed to delete provider.")).toBeVisible();
    expect(mocks.loads).toHaveBeenCalledTimes(loadsBefore);
    await expectProviderStillListed();
  });

  it("shows a failed Disable beside the list", async () => {
    mocks.disable.mockRejectedValue({ status: 500, body: { message: "boom" } });
    await render(AdminPage);
    await expectProviderStillListed();
    const loadsBefore = mocks.loads.mock.calls.length;

    await page.getByRole("button", { name: "Disable" }).click();

    await expect
      .element(page.getByText("Failed to change whether this provider is enabled."))
      .toBeVisible();
    expect(mocks.loads).toHaveBeenCalledTimes(loadsBefore);
    await expectProviderStillListed();
  });

  it("says Nocturne did not change the provider when the override on Disable is declined", async () => {
    mocks.disable.mockRejectedValueOnce(lockedOut);
    await render(AdminPage);

    await page.getByRole("button", { name: "Disable" }).click();
    await answer("Cancel");

    await expect.element(page.getByText("Nocturne did not change the provider.")).toBeVisible();
    expect(mocks.disable).toHaveBeenCalledTimes(1);
    await expectProviderStillListed();
  });

  it("keeps the question about a deletion when the refusal of another change arrives", async () => {
    let refuse!: (err: unknown) => void;
    mocks.disable.mockReturnValueOnce(new Promise((_, reject) => (refuse = reject)));
    mocks.remove.mockResolvedValue(undefined);
    await render(AdminPage);

    await page.getByRole("button", { name: "Disable" }).click();
    await page.getByRole("button", { name: "Delete" }).click();
    await expect.element(page.getByText('Delete provider "Google"?')).toBeVisible();
    refuse(lockedOut);
    await expect.element(page.getByText("Continue anyway?")).toBeVisible();
    await page.getByRole("button", { name: "Cancel" }).last().click();

    await answer("Delete");
    await vi.waitFor(() => expect(mocks.remove).toHaveBeenCalledOnce());
    expect(mocks.disable).toHaveBeenCalledOnce();
  });

  it("says Nocturne did not change the provider when the override on Delete is declined", async () => {
    mocks.remove.mockRejectedValueOnce(lockedOut);
    await render(AdminPage);

    await page.getByRole("button", { name: "Delete" }).click();
    await answer("Delete");
    await page
      .getByRole("alertdialog", { name: "Continue anyway?" })
      .getByRole("button", { name: "Cancel" })
      .click();

    await expect.element(page.getByText("Nocturne did not change the provider.")).toBeVisible();
    expect(mocks.remove).toHaveBeenCalledTimes(1);
    await expectProviderStillListed();
  });

  it("tells a refusal of a provider that comes from configuration where to change it", async () => {
    mocks.disable.mockRejectedValue({
      status: 409,
      body: {
        message: "Identity providers come from configuration, so they are changed there.",
        code: "oidc_provider_config_managed",
      },
    });
    await render(AdminPage);

    await page.getByRole("button", { name: "Disable" }).click();

    await expect
      .element(page.getByText("Identity providers come from configuration. Change them there."))
      .toBeVisible();
    expect(page.getByRole("alertdialog").query()).toBeNull();
    await expectProviderStillListed();
  });

  it("reloads the list after a successful action and clears an earlier notice", async () => {
    mocks.disable.mockRejectedValueOnce({ status: 500, body: { message: "boom" } });
    mocks.disable.mockResolvedValueOnce(undefined);
    await render(AdminPage);

    await page.getByRole("button", { name: "Disable" }).click();
    await expect
      .element(page.getByText("Failed to change whether this provider is enabled."))
      .toBeVisible();
    await vi.waitFor(() => expect(mocks.loads).toHaveBeenCalled());
    const loadsBefore = mocks.loads.mock.calls.length;

    await page.getByRole("button", { name: "Disable" }).click();

    await vi.waitFor(() => expect(mocks.loads.mock.calls.length).toBeGreaterThan(loadsBefore));
    await expect
      .element(page.getByText("Failed to change whether this provider is enabled."))
      .not.toBeInTheDocument();
    await expectProviderStillListed();
  });
});
