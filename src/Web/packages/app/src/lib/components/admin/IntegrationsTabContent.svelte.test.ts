import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, vi } from "vitest";
import IntegrationsTabContent from "./integrations-tab-content-test-wrapper.svelte";
import type { PlatformSettingsSummary } from "#lib/api/index.js";
import { missingScopeError } from "#lib/forms/submit-messages.svelte.js";

const toastError = vi.hoisted(() => vi.fn());

vi.mock("svelte-sonner", () => ({
  toast: { error: toastError, success: vi.fn() },
}));

const callback = "https://nocturne.example/api/v4/google-health/oauth/callback";
const clientId = "test.apps.googleusercontent.com";
const platform: PlatformSettingsSummary = {
  category: "google-health",
  enabled: true,
  configuredFields: ["clientId", "clientSecret", "redirectUri"],
  fields: [
    { name: "clientId", label: "Client ID", required: true, plain: true, value: clientId },
    { name: "clientSecret", label: "Client secret", required: true, plain: false },
    {
      name: "redirectUri",
      label: "Callback URL",
      required: true,
      plain: true,
      value: callback,
    },
  ],
};

describe("Google Health instance settings", () => {
  it("shows the exact public callback and a masked secret within the integrations card", async () => {
    await render(IntegrationsTabContent, {
      platforms: [platform],
      onSave: vi.fn(),
      onDelete: vi.fn(),
    });
    await expect.element(page.getByRole("textbox", { name: "Callback URL" })).toHaveValue(callback);
    await expect.element(page.getByLabelText("Client secret")).toHaveAttribute("type", "password");
    await expect
      .element(page.getByText("The callback URL ends in /api/v4/google-health/oauth/callback."))
      .toBeVisible();
    await expect.element(page.getByRole("button", { name: "Save", exact: true })).toBeVisible();
  });

  it("saves through the admin callback, clears the typed secret and preserves the callback URL", async () => {
    const onSave = vi.fn().mockResolvedValue(undefined);
    await render(IntegrationsTabContent, {
      platforms: [platform],
      onSave,
      onDelete: vi.fn(),
    });
    await page.getByLabelText("Client secret").fill("replacement-secret");
    await page.getByRole("button", { name: "Save", exact: true }).click();
    await expect.poll(() => onSave.mock.calls.length).toBe(1);
    await expect.element(page.getByLabelText("Client secret")).toHaveValue("");
    await expect.element(page.getByRole("textbox", { name: "Callback URL" })).toHaveValue(callback);
  });

  it("sends the callback only when it was edited", async () => {
    const onSave = vi.fn().mockResolvedValue(undefined);
    await render(IntegrationsTabContent, { platforms: [platform], onSave, onDelete: vi.fn() });
    await page.getByRole("button", { name: "Save", exact: true }).click();
    await expect.poll(() => onSave.mock.calls.length).toBe(1);
    expect(onSave.mock.calls[0][2]).toEqual({});

    const edited = "https://other.example/api/v4/google-health/oauth/callback";
    await page.getByRole("textbox", { name: "Callback URL" }).fill(edited);
    await page.getByRole("button", { name: "Save", exact: true }).click();
    await expect.poll(() => onSave.mock.calls.length).toBe(2);
    expect(onSave.mock.calls[1][2]).toEqual({ redirectUri: edited });
  });

  it("shows the callback from the refreshed summary after a save", async () => {
    const stored = "https://stored.example/api/v4/google-health/oauth/callback";
    await render(IntegrationsTabContent, {
      platforms: [platform],
      refreshed: [
        {
          ...platform,
          fields: platform.fields!.map((field) =>
            field.name === "redirectUri" ? { ...field, value: stored } : field
          ),
        },
      ],
      onSave: vi.fn().mockResolvedValue(undefined),
      onDelete: vi.fn(),
    });
    await page.getByRole("textbox", { name: "Callback URL" }).fill(` ${stored} `);
    await page.getByRole("button", { name: "Save", exact: true }).click();
    await expect.element(page.getByRole("textbox", { name: "Callback URL" })).toHaveValue(stored);
  });
});

describe("plain and secret fields", () => {
  const whatsapp: PlatformSettingsSummary = {
    category: "whatsapp",
    enabled: true,
    configuredFields: ["accessToken", "alertTemplateName"],
    fields: [
      { name: "accessToken", label: "Access Token", required: true, plain: false },
      {
        name: "alertTemplateName",
        label: "Alert Template Name",
        required: false,
        plain: true,
        value: "glucose_alert",
      },
      { name: "alertTemplateLanguage", label: "Alert Template Language", plain: true },
    ],
  };

  it("shows a stored plain value and only says that a secret is set", async () => {
    await render(IntegrationsTabContent, {
      platforms: [whatsapp],
      onSave: vi.fn(),
      onDelete: vi.fn(),
    });

    const name = page.getByLabelText("Alert Template Name");
    await expect.element(name).toHaveValue("glucose_alert");
    await expect.element(name).toHaveAttribute("type", "text");
    const token = page.getByLabelText("Access Token");
    await expect.element(token).toHaveValue("");
    await expect.element(token).toHaveAttribute("type", "password");
    await expect.element(token).toHaveAttribute("placeholder", "Leave blank to keep current value");
  });

  it("removes the credentials of a platform only once the person confirms", async () => {
    const onDelete = vi.fn().mockResolvedValue(undefined);
    await render(IntegrationsTabContent, { platforms: [whatsapp], onSave: vi.fn(), onDelete });
    const question = page.getByRole("alertdialog");

    await page.getByRole("button", { name: "Remove" }).click();
    await question.getByRole("button", { name: "Cancel" }).click();
    await expect.element(question).not.toBeInTheDocument();
    expect(onDelete).not.toHaveBeenCalled();

    await page.getByRole("button", { name: "Remove" }).click();
    await question.getByRole("button", { name: "Remove" }).click();
    await expect.poll(() => onDelete.mock.calls).toEqual([["whatsapp"]]);
  });

  it("asks for a plain value again when the stored one cannot be read", async () => {
    await render(IntegrationsTabContent, {
      platforms: [{ ...whatsapp, fields: whatsapp.fields!.map(({ value: _, ...field }) => field) }],
      onSave: vi.fn(),
      onDelete: vi.fn(),
    });

    await expect
      .element(page.getByLabelText("Alert Template Name"))
      .toHaveAttribute("placeholder", "The saved value cannot be read. Enter it again.");
    await expect
      .element(page.getByLabelText("Alert Template Language"))
      .toHaveAttribute("placeholder", "Not set");
  });

  it("sends an emptied plain field blank, leaves the untouched ones out, and shows what is stored", async () => {
    const onSave = vi.fn().mockResolvedValue(undefined);
    await render(IntegrationsTabContent, {
      platforms: [whatsapp],
      refreshed: [
        {
          ...whatsapp,
          configuredFields: ["accessToken"],
          fields: whatsapp.fields!.map(({ value: _, ...field }) => field),
        },
      ],
      onSave,
      onDelete: vi.fn(),
    });

    await page.getByLabelText("Alert Template Name").fill("");
    await expect
      .element(page.getByLabelText("Alert Template Name"))
      .toHaveAttribute("placeholder", "Not set");
    await page.getByRole("button", { name: "Save", exact: true }).click();

    await expect.poll(() => onSave.mock.calls.length).toBe(1);
    expect(onSave.mock.calls[0][2]).toEqual({ alertTemplateName: "" });
    const name = page.getByLabelText("Alert Template Name");
    await expect.element(name).toHaveValue("");
    await expect.element(name).toHaveAttribute("placeholder", "Not set");
  });
});

describe("a refused save", () => {
  it("describes a missing_scope refusal in the app's sentence, never the scope", async () => {
    const onSave = vi.fn().mockRejectedValue({
      status: 403,
      body: {
        message: "This operation requires the 'tenant.settings' scope.",
        code: "missing_scope",
      },
    });
    await render(IntegrationsTabContent, { platforms: [platform], onSave, onDelete: vi.fn() });
    await page.getByRole("button", { name: "Save", exact: true }).click();

    await expect.poll(() => toastError.mock.calls.length).toBe(1);
    const [, options] = toastError.mock.calls[0];
    expect(options.description).toBe(missingScopeError());
    expect(options.description).not.toContain("tenant.settings");
  });
});
