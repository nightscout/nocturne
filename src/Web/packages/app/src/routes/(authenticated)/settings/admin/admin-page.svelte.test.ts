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
  getAll: () => remoteQuery(() => [provider]),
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

describe("administration page: editing an identity provider", () => {
  beforeEach(() => {
    mocks.update.mockReset();
    mocks.disable.mockReset();
    vi.spyOn(window, "confirm").mockReturnValue(true);
  });

  afterEach(() => {
    vi.restoreAllMocks();
  });

  async function switchOffAndSave() {
    render(AdminPage);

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
        body: { message: "Members would be locked out." },
      })
      .mockResolvedValueOnce(provider);
    await switchOffAndSave();

    await vi.waitFor(() => expect(mocks.update).toHaveBeenCalledTimes(2));
    expect(mocks.update).toHaveBeenNthCalledWith(2, {
      id: provider.id,
      request: expect.objectContaining({ isEnabled: false }),
      force: true,
    });
    expect(window.confirm).toHaveBeenCalledTimes(1);
    expect(mocks.disable).not.toHaveBeenCalled();
  });

  it("does not force the edit when the person declines the override", async () => {
    vi.mocked(window.confirm).mockReturnValue(false);
    mocks.update.mockRejectedValueOnce({
      status: 409,
      body: { message: "Members would be locked out." },
    });
    await switchOffAndSave();

    await vi.waitFor(() => expect(window.confirm).toHaveBeenCalledTimes(1));
    expect(mocks.update).toHaveBeenCalledTimes(1);
    expect(mocks.update).toHaveBeenCalledWith(expect.objectContaining({ force: false }));
    expect(mocks.disable).not.toHaveBeenCalled();
  });

  it("keeps the dialog open with the edit and says it was not saved when the override is declined", async () => {
    vi.mocked(window.confirm).mockReturnValue(false);
    mocks.update.mockRejectedValueOnce({
      status: 409,
      body: { message: "Members would be locked out." },
    });
    render(AdminPage);

    await page.getByRole("button", { name: "Edit" }).click();
    await page.getByLabelText("Name").fill("Google renamed");
    await page.getByLabelText("Enabled", { exact: true }).click();
    await page.getByRole("button", { name: "Save changes" }).click();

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
