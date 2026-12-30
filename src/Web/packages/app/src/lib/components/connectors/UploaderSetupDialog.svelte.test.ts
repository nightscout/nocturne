import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, beforeEach, vi } from "vitest";
import { UploaderPlatform, type UploaderApp } from "@nocturne/api-client";
import {
  pendingQuery,
  remoteQuery,
  remoteQueryError,
  type RemoteQueryStub,
} from "#lib/test-stubs/remote-resource.js";

const { create } = vi.hoisted(() => ({ create: vi.fn() }));

const ALL_SCOPES = ["health.read", "health.readwrite", "therapy.readwrite", "settings.admin"];

let scopeOptions: RemoteQueryStub<unknown>;

vi.mock("#lib/api/generated/directGrants.generated.remote.js", () => ({
  create: (...args: unknown[]) => create(...args),
  getScopeOptions: () => scopeOptions,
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

const delegable = (scopes: string[]) => remoteQuery(() => ({ delegableScopes: scopes }));
const clientSwitch = () =>
  page.getByRole("switch", { name: "Let this phone send commands to your AAPS phone" });
const mainPhoneSwitch = () =>
  page.getByRole("switch", { name: "Let your AAPS phone get commands from paired phones" });

beforeEach(() => {
  scopeOptions = delegable(ALL_SCOPES);
});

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
    expect(create).toHaveBeenCalledWith({ label: "AndroidAPS", scopes: ["health.readwrite"] });
    await expect
      .element(page.getByRole("button", { name: "Create API token" }))
      .not.toBeInTheDocument();
  });

  it("adds only full settings access to the key of an AAPS phone that gets commands", async () => {
    await render(UploaderSetupDialog, { open: true, selectedUploader: AAPS });

    await mainPhoneSwitch().click();
    await expect.element(page.getByText(/full access to Nightscout settings/)).toBeVisible();
    await page.getByRole("button", { name: "Create API token" }).click();

    await expect.element(page.getByText("noc_created")).toBeVisible();
    expect(create).toHaveBeenCalledWith({
      label: "AndroidAPS",
      scopes: ["health.readwrite", "settings.admin"],
    });
  });

  it("offers full settings access only for AAPS, and does not carry it to another app", async () => {
    const { rerender } = await render(UploaderSetupDialog, { open: true, selectedUploader: AAPS });
    await mainPhoneSwitch().click();

    await rerender({ open: true, selectedUploader: JUGGLUCO });
    await expect.element(mainPhoneSwitch()).not.toBeInTheDocument();
    await page.getByRole("button", { name: "Create API token" }).click();

    await expect.element(page.getByText("noc_created")).toBeVisible();
    expect(create).toHaveBeenCalledWith({ label: "Juggluco", scopes: ["health.readwrite"] });
  });

  it.each([
    ["settings.admin", ["health.read", "health.readwrite", "therapy.readwrite"]],
    ["therapy.readwrite", ["health.read", "settings.admin"]],
  ])("does not offer a switch to someone who cannot give %s", async (_, scopes) => {
    scopeOptions = delegable(scopes);
    await render(UploaderSetupDialog, { open: true, selectedUploader: AAPS });

    await expect.element(clientSwitch()).toBeDisabled();
    await expect.element(clientSwitch()).toHaveAccessibleDescription(/does not include it/);
    await expect.element(mainPhoneSwitch()).toBeDisabled();
    await expect.element(mainPhoneSwitch()).toHaveAccessibleDescription(/does not include it/);
  });

  it("keeps the switches off while the access of the user is not known", async () => {
    scopeOptions = pendingQuery();
    await render(UploaderSetupDialog, { open: true, selectedUploader: AAPS });

    await expect.element(clientSwitch()).toBeDisabled();
    await expect.element(mainPhoneSwitch()).toBeDisabled();
    await expect.element(page.getByText(/does not include it/)).not.toBeInTheDocument();
  });

  it("starts over with the choice off when the box opens again", async () => {
    const { rerender } = await render(UploaderSetupDialog, { open: true, selectedUploader: AAPS });
    await mainPhoneSwitch().click();
    await page.getByRole("button", { name: "Create API token" }).click();
    await expect.element(page.getByText("noc_created")).toBeVisible();

    await rerender({ open: false, selectedUploader: AAPS });
    await expect.element(page.getByRole("dialog")).not.toBeInTheDocument();
    await rerender({ open: true, selectedUploader: AAPS });

    await expect.element(mainPhoneSwitch()).not.toBeChecked();
    await expect.element(page.getByText("noc_created")).not.toBeInTheDocument();
    await page.getByRole("button", { name: "Create API token" }).click();
    await expect.element(page.getByText("noc_created")).toBeVisible();
    expect(create).toHaveBeenLastCalledWith({ label: "AndroidAPS", scopes: ["health.readwrite"] });
  });

  it("does not show a token that arrives late as the token of another app", async () => {
    let answer!: (result: { token: string }) => void;
    create.mockReturnValue(new Promise((resolve) => (answer = resolve)));
    const { rerender } = await render(UploaderSetupDialog, { open: true, selectedUploader: AAPS });
    await mainPhoneSwitch().click();
    await page.getByRole("button", { name: "Create API token" }).click();

    await rerender({ open: true, selectedUploader: JUGGLUCO });
    answer({ token: "noc_late" });

    await expect.element(page.getByRole("button", { name: "Create API token" })).toBeEnabled();
    await expect.element(page.getByText("noc_late")).not.toBeInTheDocument();
  });

  it("says so when the access of the user cannot be read", async () => {
    scopeOptions = remoteQueryError(new Error("down"));
    await render(UploaderSetupDialog, { open: true, selectedUploader: AAPS });

    await expect.element(mainPhoneSwitch()).toBeDisabled();
    await expect
      .element(mainPhoneSwitch())
      .toHaveAccessibleDescription(/Could not load your access/);

    const refresh = vi.spyOn(scopeOptions, "refresh").mockResolvedValue();
    await page.getByRole("button", { name: "Try again" }).last().click();
    expect(refresh).toHaveBeenCalledOnce();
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

    await expect
      .element(clientSwitch())
      .toHaveAccessibleDescription(/pairing keys of all paired phones/);
    await clientSwitch().click();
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
