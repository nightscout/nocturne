import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, beforeEach, vi } from "vitest";
import { UploaderPlatform, type UploaderApp } from "@nocturne/api-client";

const { create } = vi.hoisted(() => ({ create: vi.fn() }));

vi.mock("#lib/api/generated/directGrants.generated.remote.js", () => ({
  create: (...args: unknown[]) => create(...args),
}));

vi.mock("#lib/api/generated/services.generated.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return { getActiveDataSources: () => remoteQuery(() => []) };
});

import UploaderSetupDialog from "./UploaderSetupDialog.svelte";

const AAPS: UploaderApp = { id: "aaps", name: "AndroidAPS", platform: UploaderPlatform.Android };
const JUGGLUCO: UploaderApp = {
  id: "juggluco",
  name: "Juggluco",
  platform: UploaderPlatform.Android,
};
const ROCKIT: UploaderApp = { id: "rockit", name: "Rockit", platform: UploaderPlatform.Mobile };

describe("UploaderSetupDialog quick connect", () => {
  it.each([
    ["xdrip", "QR code to connect xDrip+"],
    ["prelude", "QR code to connect Prelude"],
  ])("shows the QR code of %s", async (id, alt) => {
    await render(UploaderSetupDialog, {
      open: true,
      selectedUploader: { id, name: id, platform: UploaderPlatform.Android },
    });

    await expect.element(page.getByRole("img", { name: alt })).toBeVisible();
  });
});

describe("UploaderSetupDialog API key", () => {
  beforeEach(() => {
    create.mockReset();
    create.mockResolvedValue({ token: "noc_created" });
  });

  it("shows the generated key in the instructions", async () => {
    await render(UploaderSetupDialog, { open: true, selectedUploader: AAPS });

    await page.getByRole("button", { name: "Create API token" }).click();

    await expect.element(page.getByText("noc_created")).toBeVisible();
    expect(create).toHaveBeenCalledWith(expect.objectContaining({ scopes: ["health.readwrite"] }));
    await expect
      .element(page.getByRole("button", { name: "Create API token" }))
      .not.toBeInTheDocument();
  });

  it("tells an AAPS user where the URL and key go", async () => {
    await render(UploaderSetupDialog, { open: true, selectedUploader: AAPS });

    await expect.element(page.getByText(/NS access token/)).toBeVisible();
  });

  it("makes a read-only QR code for AAPSClient", async () => {
    await render(UploaderSetupDialog, { open: true, selectedUploader: AAPS });

    await page.getByRole("button", { name: "Make QR code" }).click();

    await expect
      .element(page.getByRole("img", { name: "QR code to connect AAPSClient" }))
      .toBeVisible();
    expect(create).toHaveBeenCalledWith({ label: "AAPSClient", scopes: ["health.read"] });
    await expect.element(page.getByText("This phone can only read your data.")).toBeVisible();
    await expect.element(page.getByText("noc_created")).not.toBeInTheDocument();
  });

  it("adds the scopes AAPSClient commands need, and says what they show, when the user asks for them", async () => {
    await render(UploaderSetupDialog, { open: true, selectedUploader: AAPS });

    await expect.element(page.getByText(/including the pairing keys/)).toBeVisible();
    await page
      .getByRole("switch", { name: "Let this phone send commands to your AAPS phone" })
      .click();
    await page.getByRole("button", { name: "Make QR code" }).click();

    await expect.element(page.getByText(/send commands to your AAPS phone\./)).toBeVisible();
    expect(create).toHaveBeenCalledWith({
      label: "AAPSClient",
      scopes: ["health.read", "therapy.readwrite", "settings.admin"],
    });
  });

  it("offers the AAPSClient QR code only for AAPS", async () => {
    await render(UploaderSetupDialog, { open: true, selectedUploader: JUGGLUCO });

    await expect.element(page.getByRole("button", { name: "Create API token" })).toBeVisible();
    await expect
      .element(page.getByRole("button", { name: "Make QR code" }))
      .not.toBeInTheDocument();
  });

  it("tells a Rockit user to sign in from the app instead of making a key", async () => {
    await render(UploaderSetupDialog, { open: true, selectedUploader: ROCKIT });

    await expect.element(page.getByText(/select Add an upload/)).toBeVisible();
    await expect
      .element(page.getByRole("button", { name: "Create API token" }))
      .not.toBeInTheDocument();
  });

  it("keeps the reason when the key cannot be created", async () => {
    create.mockRejectedValue({ status: 400, body: { message: "Label already used." } });
    await render(UploaderSetupDialog, { open: true, selectedUploader: JUGGLUCO });

    await page.getByRole("button", { name: "Create API token" }).click();

    await expect.element(page.getByText("Label already used.")).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Create API token" })).toBeVisible();
  });

  it("links to the uploader's website", async () => {
    await render(UploaderSetupDialog, {
      open: true,
      selectedUploader: { ...JUGGLUCO, url: "https://juggluco.example" },
    });

    await expect
      .element(page.getByRole("link", { name: "Visit Juggluco website" }))
      .toHaveAttribute("href", "https://juggluco.example");
  });
});
