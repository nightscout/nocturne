import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, vi } from "vitest";
import { overlayFocused } from "#lib/test-utils/overlay-focus.js";
import OidcProviderDialog from "./OidcProviderDialog.svelte";
import {
  OidcProviderType,
  type OidcProviderResponse,
  type TenantRoleDto,
} from "@nocturne/api-client";

function make_provider(overrides: Partial<OidcProviderResponse> = {}): OidcProviderResponse {
  return {
    id: "provider-1",
    name: "Test Provider",
    issuerUrl: "https://accounts.example.com",
    clientId: "client-123",
    hasSecret: true,
    scopes: ["openid", "profile", "email"],
    defaultRoles: ["readable"],
    isEnabled: true,
    displayOrder: 5,
    icon: "google",
    buttonColor: "#4285f4",
    ...overrides,
  };
}

const NO_ROLES: TenantRoleDto[] = [];

function default_props(overrides: Record<string, unknown> = {}) {
  return {
    open: false,
    editingProvider: null,
    roles: NO_ROLES,
    onSave: vi.fn(async () => true),
    onCancel: vi.fn(),
    ...overrides,
  };
}

describe("OidcProviderDialog", () => {
  it("does not render dialog content when open is false", async () => {
    await render(OidcProviderDialog, default_props({ open: false }));

    await expect.element(page.getByText("Add identity provider")).not.toBeInTheDocument();
  });

  it("closes after a save that went through", async () => {
    const onSave = vi.fn(async () => true);
    await render(OidcProviderDialog, default_props({ open: true, onSave }));

    await page.getByRole("button", { name: "Create provider" }).click();

    await vi.waitFor(() => expect(onSave).toHaveBeenCalledTimes(1));
    await expect.element(page.getByText("Add identity provider")).not.toBeInTheDocument();
  });

  it("stays open and says nothing was saved when the save did not happen", async () => {
    const onSave = vi.fn(async () => false);
    await render(OidcProviderDialog, default_props({ open: true, onSave }));

    await page.getByRole("button", { name: "Create provider" }).click();

    await expect
      .element(
        page.getByText("Nocturne did not save the provider. Your changes are still in this form.")
      )
      .toBeVisible();
    await expect.element(page.getByText("Add identity provider")).toBeVisible();
  });

  it("shows a failed save beside the Save button, in view and announced", async () => {
    const onSave = vi.fn(async () => {
      throw new Error("refused");
    });
    await render(OidcProviderDialog, default_props({ open: true, onSave }));
    await overlayFocused();

    await page.getByRole("button", { name: "Create provider" }).click();

    const alert = page.getByRole("alert");
    await expect.element(alert).toBeVisible();
    await expect.element(alert).toBeInViewport();
    await expect.element(page.getByRole("button", { name: "Create provider" })).toBeInViewport();
  });

  it("tells a refusal of a provider that comes from configuration where to change it", async () => {
    const onSave = vi.fn(async () => {
      throw {
        status: 409,
        body: {
          message: "Identity providers come from configuration, so they are changed there.",
          code: "oidc_provider_config_managed",
        },
      };
    });
    await render(OidcProviderDialog, default_props({ open: true, onSave }));

    await page.getByRole("button", { name: "Create provider" }).click();

    await expect
      .element(page.getByText("Identity providers come from configuration. Change them there."))
      .toBeVisible();
  });

  it("tells a refusal over a changed issuer to enter the client secret again", async () => {
    const onSave = vi.fn(async () => {
      throw { status: 400, body: { message: "English", code: "client_secret_required" } };
    });
    await render(OidcProviderDialog, default_props({ open: true, onSave }));

    await page.getByRole("button", { name: "Create provider" }).click();

    await expect.element(page.getByText(/Enter the client secret again/)).toBeVisible();
  });

  it("renders Add Identity Provider title when open with no editingProvider", async () => {
    await render(OidcProviderDialog, default_props({ open: true }));

    await expect.element(page.getByText("Add identity provider")).toBeVisible();
    await expect
      .element(
        page.getByText(
          "Configure an external identity provider (OpenID Connect or OAuth 2.0) for single sign-on."
        )
      )
      .toBeVisible();
  });

  it("shows all form fields", async () => {
    await render(OidcProviderDialog, default_props({ open: true }));

    await expect.element(page.getByLabelText("Name")).toBeVisible();
    await expect.element(page.getByLabelText("Issuer URL")).toBeVisible();
    await expect.element(page.getByLabelText("Client ID")).toBeVisible();
    await expect.element(page.getByLabelText("Client secret", { exact: true })).toBeVisible();
    await expect.element(page.getByLabelText("Scopes")).toBeVisible();
    await expect.element(page.getByLabelText("Default roles")).toBeVisible();
    await expect.element(page.getByLabelText("Icon")).toBeVisible();
    await expect.element(page.getByLabelText("Button color")).toBeVisible();
    await expect.element(page.getByLabelText("Display order")).toBeVisible();
    await expect.element(page.getByLabelText("Enabled")).toBeVisible();
  });

  it("offers to keep the stored secret only when it can be read", async () => {
    const { rerender } = await render(
      OidcProviderDialog,
      default_props({ open: true, editingProvider: make_provider() })
    );
    const secret = page.getByLabelText("Client secret", { exact: true });
    await expect.element(secret).toHaveAttribute("placeholder", "Leave blank to keep existing");

    await rerender({ editingProvider: make_provider({ clientSecretUnreadable: true }) });

    await expect.element(secret).toHaveAttribute("placeholder", "");
  });

  it("asks for the secret again when the provider gets another address", async () => {
    await render(
      OidcProviderDialog,
      default_props({ open: true, editingProvider: make_provider() })
    );
    const save = page.getByRole("button", { name: "Save changes" });
    const again = page.getByText("The address of the provider changed. Enter the secret again.");
    await overlayFocused();
    await expect.element(save).toBeEnabled();
    await expect.element(again).not.toBeInTheDocument();

    await page.getByLabelText("Issuer URL").fill("https://idp.other.example");
    await expect.element(again).toBeVisible();
    await expect.element(save).toBeDisabled();

    await page.getByLabelText("Client secret", { exact: true }).fill("new-secret");
    await expect.element(again).not.toBeInTheDocument();
    await expect.element(save).toBeEnabled();
  });

  it("leaves email matching to the issuer default on a new provider", async () => {
    const onSave = vi.fn(async (_data: Record<string, unknown>) => true);
    await render(OidcProviderDialog, default_props({ open: true, onSave }));

    await expect
      .element(page.getByText("Nocturne sets this for Google, Apple and GitHub when you save."))
      .toBeVisible();
    await page.getByRole("button", { name: "Create provider" }).click();

    await vi.waitFor(() => expect(onSave).toHaveBeenCalledTimes(1));
    expect(onSave.mock.calls[0][0].trustEmailForAccountMatching).toBeUndefined();
  });

  it("sends the email matching choice made on an existing provider", async () => {
    const onSave = vi.fn(async (_data: Record<string, unknown>) => true);
    await render(
      OidcProviderDialog,
      default_props({
        open: true,
        onSave,
        editingProvider: make_provider({ trustEmailForAccountMatching: true }),
      })
    );

    const box = page.getByLabelText("Find accounts by verified email");
    await expect.element(box).toBeChecked();
    await box.click();
    await page.getByRole("button", { name: "Save changes" }).click();

    await vi.waitFor(() => expect(onSave).toHaveBeenCalledTimes(1));
    expect(onSave.mock.calls[0][0].trustEmailForAccountMatching).toBe(false);
  });

  it("leaves email matching to the new issuer's default when the issuer changes", async () => {
    const onSave = vi.fn(async (_data: Record<string, unknown>) => true);
    await render(
      OidcProviderDialog,
      default_props({
        open: true,
        onSave,
        editingProvider: make_provider({ trustEmailForAccountMatching: true }),
      })
    );
    const box = page.getByRole("checkbox", { name: "Find accounts by verified email" });
    await expect.element(box).toBeChecked();
    await overlayFocused();

    await page.getByLabelText("Issuer URL").fill("https://accounts.example.com/");
    await expect.element(box).toBeChecked();

    await page.getByLabelText("Issuer URL").fill("https://idp.other.example");
    await expect.element(box).not.toBeInTheDocument();
    await page.getByLabelText("Client secret", { exact: true }).fill("new-secret");
    await page.getByRole("button", { name: "Save changes" }).click();

    await vi.waitFor(() => expect(onSave).toHaveBeenCalledTimes(1));
    expect(onSave.mock.calls[0][0].trustEmailForAccountMatching).toBeUndefined();
  });

  it("shows Create Provider button for new provider", async () => {
    await render(OidcProviderDialog, default_props({ open: true }));

    await expect.element(page.getByRole("button", { name: "Create provider" })).toBeVisible();
  });

  it("shows Edit Identity Provider title when editingProvider is set", async () => {
    const provider = make_provider();

    await render(OidcProviderDialog, default_props({ open: true, editingProvider: provider }));

    await expect.element(page.getByText("Edit identity provider")).toBeVisible();
  });

  it("shows Save Changes button when editingProvider is set", async () => {
    const provider = make_provider();

    await render(OidcProviderDialog, default_props({ open: true, editingProvider: provider }));

    await expect.element(page.getByRole("button", { name: "Save changes" })).toBeVisible();
  });

  it("pre-fills form fields from editingProvider data", async () => {
    const provider = make_provider({
      name: "Google",
      issuerUrl: "https://accounts.google.com",
      clientId: "google-client-id",
      scopes: ["openid", "profile"],
      defaultRoles: ["readable", "admin"],
      icon: "google",
      buttonColor: "#4285f4",
      displayOrder: 3,
      isEnabled: true,
    });

    await render(OidcProviderDialog, default_props({ open: true, editingProvider: provider }));

    await expect.element(page.getByLabelText("Name")).toHaveValue("Google");
    await expect
      .element(page.getByLabelText("Issuer URL"))
      .toHaveValue("https://accounts.google.com");
    await expect.element(page.getByLabelText("Client ID")).toHaveValue("google-client-id");
    await expect.element(page.getByLabelText("Client secret", { exact: true })).toHaveValue("");
    await expect.element(page.getByLabelText("Scopes")).toHaveValue("openid, profile");
    await expect.element(page.getByLabelText("Default roles")).toHaveValue("readable, admin");
    await expect.element(page.getByLabelText("Icon")).toHaveValue("google");
    await expect.element(page.getByLabelText("Button color")).toHaveValue("#4285f4");
  });

  it("Test Connection button is disabled when Issuer URL and Client ID are empty", async () => {
    await render(OidcProviderDialog, default_props({ open: true }));

    await expect.element(page.getByRole("button", { name: "Test connection" })).toBeDisabled();
  });

  it("Cancel button is present when dialog is open", async () => {
    await render(OidcProviderDialog, default_props({ open: true }));

    await expect.element(page.getByRole("button", { name: "Cancel" })).toBeVisible();
  });

  it("shows default scopes value for new provider", async () => {
    await render(OidcProviderDialog, default_props({ open: true }));

    await expect.element(page.getByLabelText("Scopes")).toHaveValue("openid profile email");
  });

  it("shows default roles value for new provider", async () => {
    await render(OidcProviderDialog, default_props({ open: true }));

    await expect.element(page.getByLabelText("Default roles")).toHaveValue("readable");
  });

  describe("removing the stored client secret", () => {
    const removal = () => page.getByLabelText("Remove the stored client secret");

    async function edit(overrides: Partial<OidcProviderResponse> = {}) {
      const onSave = vi.fn(async (_data: Record<string, unknown>) => true);
      await render(
        OidcProviderDialog,
        default_props({ open: true, onSave, editingProvider: make_provider(overrides) })
      );
      await overlayFocused();
      return async () => {
        await page.getByRole("button", { name: "Save changes" }).click();
        await vi.waitFor(() => expect(onSave).toHaveBeenCalledTimes(1));
        return onSave.mock.calls[0][0];
      };
    }

    it("keeps the secret unless the administrator asks to remove it", async () => {
      const save = await edit();
      await expect.element(removal()).not.toBeChecked();

      expect(await save()).toMatchObject({
        clientSecret: undefined,
        removeClientSecret: undefined,
      });
    });

    it("removes the secret when asked", async () => {
      const save = await edit();
      await removal().click();

      expect(await save()).toMatchObject({ clientSecret: undefined, removeClientSecret: true });
    });

    it("offers the removal of a secret that cannot be read", async () => {
      const save = await edit({ clientSecretUnreadable: true });
      await removal().click();

      expect(await save()).toMatchObject({ removeClientSecret: true });
    });

    it("replaces the secret, and does not remove it, once a new one is typed", async () => {
      const save = await edit();
      await removal().click();
      await page.getByLabelText("Client secret", { exact: true }).fill("new-secret");
      await expect.element(removal()).not.toBeInTheDocument();

      expect(await save()).toMatchObject({
        clientSecret: "new-secret",
        removeClientSecret: undefined,
      });
    });

    it.each([
      ["the provider has no secret", { hasSecret: false }],
      ["the provider is Apple", { providerType: OidcProviderType.Apple }],
    ])("is not offered when %s", async (_name, overrides) => {
      await edit(overrides);

      expect(removal().elements()).toHaveLength(0);
    });
  });

  describe("Sign in with Apple", () => {
    const apple = () =>
      make_provider({
        name: "Apple",
        providerType: OidcProviderType.Apple,
        issuerUrl: "https://appleid.apple.com",
        clientId: "com.example.signin",
        scopes: ["openid", "name", "email"],
        icon: "apple",
        buttonColor: "#000000",
        apple: { teamId: "A1B2C3D4E5", keyId: "F6G7H8I9J0", primaryAppId: "com.example.app" },
      });

    it("asks for the Services ID, team, key and private key", async () => {
      await render(OidcProviderDialog, default_props({ open: true, editingProvider: apple() }));

      await expect.element(page.getByLabelText("Services ID")).toHaveValue("com.example.signin");
      await expect.element(page.getByLabelText("Team ID")).toHaveValue("A1B2C3D4E5");
      await expect.element(page.getByLabelText("Key ID")).toHaveValue("F6G7H8I9J0");
      await expect.element(page.getByLabelText("Private key")).toHaveValue("");
      await expect
        .element(page.getByLabelText("Client secret", { exact: true }))
        .not.toBeInTheDocument();
    });

    it("shows the URLs to register with Apple", async () => {
      await render(OidcProviderDialog, default_props({ open: true, editingProvider: apple() }));

      await expect
        .element(page.getByText("{your-domain}/api/auth/oidc/apple/callback"))
        .toBeVisible();
      await expect
        .element(page.getByText("{your-domain}/api/auth/oidc/apple/notifications"))
        .toBeVisible();
    });

    it("saves the team and key IDs with the provider", async () => {
      const onSave = vi.fn(async (_data: Record<string, unknown>) => {});
      await render(
        OidcProviderDialog,
        default_props({ open: true, editingProvider: apple(), onSave })
      );

      await overlayFocused();
      await page.getByLabelText("Key ID").fill("NEWKEY0001");
      await page.getByRole("button", { name: "Save changes" }).click();

      await expect.poll(() => onSave.mock.calls.length).toBe(1);
      expect(onSave.mock.calls[0][0]).toMatchObject({
        providerType: OidcProviderType.Apple,
        apple: { teamId: "A1B2C3D4E5", keyId: "NEWKEY0001", primaryAppId: "com.example.app" },
        oAuth2: undefined,
      });
    });

    it("does not save without the Primary App ID", async () => {
      await render(OidcProviderDialog, default_props({ open: true, editingProvider: apple() }));

      await overlayFocused();
      await page.getByLabelText("Primary App ID").fill("");
      await expect.element(page.getByLabelText("Primary App ID")).toHaveValue("");
      await expect.element(page.getByRole("button", { name: "Save changes" })).toBeDisabled();
    });
  });
});
