import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, vi } from "vitest";
import ConnectorConfigForm from "./ConnectorConfigForm.svelte";

const testSchema = {
  type: "object",
  properties: {
    serverUrl: { type: "string", default: "" },
    pollingInterval: {
      type: "integer",
      default: 300,
      minimum: 60,
      maximum: 3600,
    },
    enabled: { type: "boolean", default: true },
  },
  secrets: ["apiKey"],
};

// Add apiKey to properties so the secret field renders
const schemaWithSecretProp = {
  ...testSchema,
  properties: {
    ...testSchema.properties,
    apiKey: { type: "string", default: "" },
  },
};

describe("ConnectorConfigForm", () => {
  it("tells a person on the Eversense form which account it needs before they save", async () => {
    await render(ConnectorConfigForm, {
      props: {
        connectorId: "eversense",
        storedConfiguration: {},
        schema: {
          type: "object",
          properties: {
            username: { type: "string" },
            patientUsername: { type: "string" },
            server: { type: "string", enum: ["US", "OUS"], default: "US" },
          },
          required: ["username"],
          secrets: [],
        },
        configuration: {},
        onSave: vi.fn(),
      },
    });

    await expect.element(page.getByText(/Eversense NOW account that follows/)).toBeVisible();
    await expect.element(page.getByText("Patient username (optional)")).toBeVisible();
    await expect.element(page.getByText("United States (US)")).toBeVisible();
  });

  it("renders string fields with labels", async () => {
    await render(ConnectorConfigForm, {
      props: {
        storedConfiguration: {},
        schema: schemaWithSecretProp,
        configuration: { serverUrl: "https://example.com", pollingInterval: 300 },
        onSave: vi.fn(),
      },
    });

    await expect.element(page.getByText("Server Url")).toBeVisible();
    const input = page.getByRole("textbox").first();
    await expect.element(input).toHaveValue("https://example.com");
  });

  it("renders boolean fields as switches", async () => {
    // Use a schema where the boolean is NOT named "enabled" since that is filtered out
    const boolSchema = {
      type: "object",
      properties: {
        syncGlucose: { type: "boolean", default: true },
      },
      secrets: [],
    };

    await render(ConnectorConfigForm, {
      props: {
        storedConfiguration: {},
        schema: boolSchema,
        configuration: { syncGlucose: true },
        onSave: vi.fn(),
      },
    });

    await expect.element(page.getByText("Sync glucose")).toBeVisible();
    const toggle = page.getByRole("switch");
    await expect.element(toggle).toBeVisible();
  });

  it("disables a switch the API locks and says why", async () => {
    await render(ConnectorConfigForm, {
      props: {
        storedConfiguration: {},
        schema: {
          type: "object",
          properties: { syncGlucose: { type: "boolean", default: false } },
          secrets: [],
        },
        configuration: { syncGlucose: false },
        lockedKeys: ["syncGlucose"],
        onSave: vi.fn(),
      },
    });

    await expect.element(page.getByRole("switch")).toBeDisabled();
    await expect
      .element(page.getByTestId("locked-syncGlucose"))
      .toMatchTextContent("Only members who can manage this site's settings can turn this on.");
  });

  it("leaves a switch the API does not lock enabled, with no reason", async () => {
    await render(ConnectorConfigForm, {
      props: {
        storedConfiguration: {},
        schema: {
          type: "object",
          properties: { syncGlucose: { type: "boolean", default: false } },
          secrets: [],
        },
        configuration: { syncGlucose: false },
        lockedKeys: [],
        onSave: vi.fn(),
      },
    });

    await expect.element(page.getByRole("switch")).toBeEnabled();
    expect(page.getByTestId("locked-syncGlucose").elements()).toHaveLength(0);
  });

  it("renders number fields with constraints info", async () => {
    await render(ConnectorConfigForm, {
      props: {
        storedConfiguration: {},
        schema: schemaWithSecretProp,
        configuration: { serverUrl: "", pollingInterval: 300 },
        onSave: vi.fn(),
      },
    });

    await expect.element(page.getByText("Polling Interval")).toBeVisible();
    await expect.element(page.getByText("Value must be between 60 and 3600")).toBeVisible();

    const numberInput = page.getByRole("spinbutton");
    await expect.element(numberInput).toHaveValue(300);
  });

  it("shows Credentials card when schema has secrets", async () => {
    await render(ConnectorConfigForm, {
      props: {
        storedConfiguration: {},
        schema: schemaWithSecretProp,
        configuration: { serverUrl: "", pollingInterval: 300 },
        onSave: vi.fn(),
      },
    });

    await expect.element(page.getByText("Credentials", { exact: true })).toBeVisible();
    await expect.element(page.getByText("Api Key")).toBeVisible();
  });

  it("shows Configured badge when hasSecrets is true", async () => {
    await render(ConnectorConfigForm, {
      props: {
        storedConfiguration: {},
        schema: schemaWithSecretProp,
        configuration: { serverUrl: "", pollingInterval: 300 },
        hasSecrets: true,
        onSave: vi.fn(),
      },
    });

    await expect.element(page.getByText("Configured")).toBeVisible();
  });

  it("shows Not configured badge when hasSecrets is false", async () => {
    await render(ConnectorConfigForm, {
      props: {
        storedConfiguration: {},
        schema: schemaWithSecretProp,
        configuration: { serverUrl: "", pollingInterval: 300 },
        hasSecrets: false,
        onSave: vi.fn(),
      },
    });

    await expect.element(page.getByText("Not configured")).toBeVisible();
  });

  it("does not show save bar initially when there are no unsaved changes", async () => {
    await render(ConnectorConfigForm, {
      props: {
        storedConfiguration: {},
        schema: schemaWithSecretProp,
        configuration: { serverUrl: "", pollingInterval: 300 },
        onSave: vi.fn(),
      },
    });

    await expect.element(page.getByText("You have unsaved changes")).not.toBeInTheDocument();
  });

  it("has show/hide toggle button for secret fields", async () => {
    await render(ConnectorConfigForm, {
      props: {
        storedConfiguration: {},
        schema: schemaWithSecretProp,
        configuration: { serverUrl: "", pollingInterval: 300 },
        onSave: vi.fn(),
      },
    });

    // The secret field should have a password input and a toggle button next to it
    const secretInput = page.getByPlaceholder("Enter to update (leave blank to keep current)");
    await expect.element(secretInput).toBeVisible();
    await expect.element(secretInput).toHaveAttribute("type", "password");

    // The toggle button is an outline button with Eye icon next to the input
    const toggleButton = page.getByRole("button").first();
    await expect.element(toggleButton).toBeVisible();
  });

  it("marks every field type whose running value comes from the environment", async () => {
    const envSchema = {
      type: "object",
      properties: {
        syncGlucose: { type: "boolean", default: false },
        region: { type: "string", enum: ["EU", "US"], default: "EU" },
        pollingInterval: { type: "integer", default: 300 },
        serverUrl: { type: "string", default: "" },
      },
      secrets: [],
    };

    await render(ConnectorConfigForm, {
      props: {
        storedConfiguration: {},
        schema: envSchema,
        configuration: {},
        effectiveConfig: {
          syncGlucose: true,
          region: "US",
          pollingInterval: 600,
          serverUrl: "https://env.example",
        },
        onSave: vi.fn(),
      },
    });

    await expect.element(page.getByText("From env").first()).toBeVisible();
    expect(page.getByText("From env").elements()).toHaveLength(4);
    await expect.element(page.getByRole("textbox").first()).toHaveValue("https://env.example");
  });

  it("does not mark a field whose environment value matches the default", async () => {
    await render(ConnectorConfigForm, {
      props: {
        storedConfiguration: {},
        schema: {
          type: "object",
          properties: { serverUrl: { type: "string", default: "https://same.example" } },
          secrets: [],
        },
        configuration: {},
        effectiveConfig: { serverUrl: "https://same.example" },
        onSave: vi.fn(),
      },
    });

    await expect.element(page.getByRole("textbox").first()).toHaveValue("https://same.example");
    expect(page.getByText("From env").elements()).toHaveLength(0);
  });

  it("offers a numeric choice by name and saves the number", async () => {
    const onSave = vi.fn().mockResolvedValue(true);
    await render(ConnectorConfigForm, {
      props: {
        storedConfiguration: {},
        schema: {
          type: "object",
          properties: {
            syncIntervalMinutes: { type: "integer", enum: [1, 5, 60, 240], default: 5 },
          },
          secrets: [],
        },
        configuration: { syncIntervalMinutes: 5 },
        onSave,
      },
    });

    await expect.element(page.getByRole("button", { name: "5 minutes" })).toBeVisible();
    expect(page.getByRole("spinbutton").elements()).toHaveLength(0);

    await page.getByRole("button", { name: "5 minutes" }).click();
    await page.getByRole("option", { name: "4 hours" }).click();
    await expect.element(page.getByRole("button", { name: "4 hours" })).toBeVisible();

    await page.getByRole("button", { name: "Save" }).click();
    await vi.waitFor(() => expect(onSave).toHaveBeenCalled());
    expect(onSave.mock.calls[0][0]).toEqual({ syncIntervalMinutes: 240 });
  });

  it("names the save and makes it the one large action when a label is given", async () => {
    const onSave = vi.fn().mockResolvedValue(true);
    await render(ConnectorConfigForm, {
      props: {
        storedConfiguration: {},
        schema: testSchema,
        configuration: { serverUrl: "https://example.com", pollingInterval: 300 },
        saveLabel: "Start import",
        onSave,
      },
    });

    await page.getByRole("textbox").first().fill("https://other.example");

    const start = page.getByRole("button", { name: "Start import" });
    await expect.element(start).toHaveClass("h-14");
    expect(page.getByRole("button", { name: "Save" }).elements()).toHaveLength(0);

    await start.click();
    await vi.waitFor(() => expect(onSave).toHaveBeenCalled());
  });

  describe("when the parent answers the save", () => {
    const secretPlaceholder = "Enter to update (leave blank to keep current)";

    async function saveAnswering(answer: boolean, edit: () => Promise<void>) {
      let settle: (saved: boolean) => void = () => {};
      const onSave = vi.fn(() => new Promise<boolean>((resolve) => (settle = resolve)));
      await render(ConnectorConfigForm, {
        props: {
          storedConfiguration: { serverUrl: "", pollingInterval: 300 },
          schema: schemaWithSecretProp,
          configuration: { serverUrl: "", pollingInterval: 300 },
          onSave,
        },
      });

      await edit();
      await expect.element(page.getByText("You have unsaved changes")).toBeVisible();
      await page.getByRole("button", { name: "Save" }).click();
      await expect.element(page.getByRole("button", { name: "Saving..." })).toBeDisabled();
      settle(answer);
      await expect.element(page.getByRole("button", { name: "Saving..." })).not.toBeInTheDocument();
      return onSave;
    }

    const typeSecret = () => page.getByPlaceholder(secretPlaceholder).fill("hunter2");
    const typeServerUrl = () => page.getByRole("textbox").first().fill("https://typed.example");

    it("keeps the typed secret and the unsaved state when nothing was saved", async () => {
      const onSave = await saveAnswering(false, typeSecret);

      expect(onSave).toHaveBeenCalledTimes(1);
      await expect.element(page.getByPlaceholder(secretPlaceholder)).toHaveValue("hunter2");
      await expect.element(page.getByText("You have unsaved changes")).toBeVisible();
    });

    it("keeps a typed value and marks it unsaved when nothing was saved", async () => {
      await saveAnswering(false, typeServerUrl);

      await expect.element(page.getByRole("textbox").first()).toHaveValue("https://typed.example");
      await expect.element(page.getByText("You have unsaved changes")).toBeVisible();
    });

    it("clears the typed secret and the unsaved state once it was saved", async () => {
      await saveAnswering(true, typeSecret);

      await expect.element(page.getByPlaceholder(secretPlaceholder)).toHaveValue("");
      await expect.element(page.getByText("You have unsaved changes")).not.toBeInTheDocument();
    });

    it("marks a typed value as saved once it was saved", async () => {
      await saveAnswering(true, typeServerUrl);

      await expect.element(page.getByRole("textbox").first()).toHaveValue("https://typed.example");
      await expect.element(page.getByText("You have unsaved changes")).not.toBeInTheDocument();
    });
  });

  describe("with nothing saved and no defaults", () => {
    const noDefaults = {
      type: "object",
      properties: { serverUrl: { type: "string" } },
      secrets: [],
    };

    it("counts the first edit as unsaved and saves it", async () => {
      const onSave = vi.fn().mockResolvedValue(true);
      await render(ConnectorConfigForm, {
        props: { storedConfiguration: {}, schema: noDefaults, configuration: {}, onSave },
      });

      await page.getByRole("textbox").fill("https://mine.example");

      await expect.element(page.getByText("You have unsaved changes")).toBeVisible();
      await page.getByRole("button", { name: "Save" }).click();
      await vi.waitFor(() => expect(onSave).toHaveBeenCalled());
      expect(onSave.mock.calls[0][0]).toEqual({ serverUrl: "https://mine.example" });
      await expect.element(page.getByText("You have unsaved changes")).not.toBeInTheDocument();
    });

    it("clears the first edit on cancel", async () => {
      await render(ConnectorConfigForm, {
        props: { storedConfiguration: {}, schema: noDefaults, configuration: {}, onSave: vi.fn() },
      });

      await page.getByRole("textbox").fill("https://mine.example");
      await page.getByRole("button", { name: "Cancel" }).click();

      await expect.element(page.getByRole("textbox")).toHaveValue("");
      await expect.element(page.getByText("You have unsaved changes")).not.toBeInTheDocument();
    });
  });

  describe("with an address Nocturne cannot read", () => {
    const addressSchema = {
      type: "object",
      properties: {
        url: { type: "string", format: "uri", "x-address": true },
        backupUrl: { type: "string", format: "uri", "x-address": true },
        pollingInterval: { type: "integer", default: 300 },
      },
      required: ["url"],
      secrets: [],
    };
    const unreadableMessage =
      "Nocturne cannot read the stored address. Enter it again or clear it.";

    async function renderUnreadable(
      unreadableAddresses: string[],
      onSave = vi.fn().mockResolvedValue(true),
      lockedKeys: string[] = []
    ) {
      const stored = {
        url: unreadableAddresses.includes("url") ? "" : "mine.example/…",
        backupUrl: unreadableAddresses.includes("backupUrl") ? "" : "backup.example/…",
        pollingInterval: 300,
      };
      await render(ConnectorConfigForm, {
        props: {
          storedConfiguration: stored,
          schema: addressSchema,
          configuration: { ...stored },
          unreadableAddresses,
          lockedKeys,
          onSave,
        },
      });
      return onSave;
    }

    it("starts the field blank and says what to do", async () => {
      await renderUnreadable(["backupUrl"]);

      const input = page.getByLabelText("Backup Url");
      await expect.element(input).toHaveValue("");
      await expect.element(input).toHaveAccessibleDescription(unreadableMessage);
      await expect
        .element(page.getByTestId("unreadable-backupUrl"))
        .toMatchTextContent(unreadableMessage);
      expect(page.getByTestId("unreadable-url").elements()).toHaveLength(0);
    });

    it("leaves an unread optional address out of a save of another field", async () => {
      const onSave = await renderUnreadable(["backupUrl"]);

      await page.getByRole("spinbutton").fill("500");
      await page.getByRole("button", { name: "Save" }).click();

      await vi.waitFor(() => expect(onSave).toHaveBeenCalled());
      expect(onSave.mock.calls[0][0]).toEqual({ pollingInterval: 500 });
    });

    it("sends the address the viewer types", async () => {
      const onSave = await renderUnreadable(["backupUrl"]);

      await page.getByLabelText("Backup Url").fill("https://backup.example/new");
      await expect.element(page.getByTestId("unreadable-backupUrl")).not.toBeInTheDocument();
      await page.getByRole("button", { name: "Save" }).click();

      await vi.waitFor(() => expect(onSave).toHaveBeenCalled());
      expect(onSave.mock.calls[0][0]).toEqual({
        backupUrl: "https://backup.example/new",
        pollingInterval: 300,
      });
    });

    it("sends a blank once the viewer clears it, and counts that as a change", async () => {
      const onSave = await renderUnreadable(["backupUrl"]);

      await expect.element(page.getByText("You have unsaved changes")).not.toBeInTheDocument();
      await page.getByRole("button", { name: "Clear address" }).click();

      await expect.element(page.getByText("You have unsaved changes")).toBeVisible();
      await expect.element(page.getByTestId("unreadable-backupUrl")).not.toBeInTheDocument();
      await expect
        .element(page.getByRole("button", { name: "Clear address" }))
        .not.toBeInTheDocument();
      await page.getByRole("button", { name: "Save" }).click();

      await vi.waitFor(() => expect(onSave).toHaveBeenCalled());
      expect(onSave.mock.calls[0][0]).toEqual({
        backupUrl: "",
        pollingInterval: 300,
      });
    });

    it("leaves the address out again when the viewer cancels a clear", async () => {
      const onSave = await renderUnreadable(["backupUrl"]);

      await page.getByRole("button", { name: "Clear address" }).click();
      await page.getByRole("button", { name: "Cancel" }).click();
      await expect
        .element(page.getByTestId("unreadable-backupUrl"))
        .toMatchTextContent(unreadableMessage);
      await page.getByRole("spinbutton").fill("500");
      await page.getByRole("button", { name: "Save" }).click();

      await vi.waitFor(() => expect(onSave).toHaveBeenCalled());
      expect(onSave.mock.calls[0][0]).toEqual({ pollingInterval: 500 });
    });

    it("shows the message on a required address, offers no clear and leaves it out", async () => {
      const onSave = await renderUnreadable(["url"]);

      await expect.element(page.getByLabelText("URL", { exact: true })).toHaveValue("");
      await expect
        .element(page.getByTestId("unreadable-url"))
        .toMatchTextContent(unreadableMessage);
      expect(page.getByRole("button", { name: "Clear address" }).elements()).toHaveLength(0);
      await page.getByRole("spinbutton").fill("500");
      await page.getByRole("button", { name: "Save" }).click();

      await vi.waitFor(() => expect(onSave).toHaveBeenCalled());
      expect(onSave.mock.calls[0][0]).not.toHaveProperty("url");
    });

    it("leaves the address out again when the viewer types and then empties it", async () => {
      const onSave = await renderUnreadable(["backupUrl"]);
      const input = page.getByLabelText("Backup Url");

      await input.fill("h");
      await expect.element(page.getByTestId("unreadable-backupUrl")).not.toBeInTheDocument();
      await input.fill("");
      await expect
        .element(page.getByTestId("unreadable-backupUrl"))
        .toMatchTextContent(unreadableMessage);
      await expect.element(page.getByRole("button", { name: "Clear address" })).toBeVisible();
      await page.getByRole("spinbutton").fill("500");
      await page.getByRole("button", { name: "Save" }).click();

      await vi.waitFor(() => expect(onSave).toHaveBeenCalled());
      expect(onSave.mock.calls[0][0]).toEqual({ pollingInterval: 500 });
    });

    it("keeps an address being changed when nothing was saved", async () => {
      let settle: (saved: boolean) => void = () => {};
      const onSave = vi.fn(() => new Promise<boolean>((resolve) => (settle = resolve)));
      await renderUnreadable(["url"], onSave);

      await page.getByRole("button", { name: "Change address" }).click();
      await page.getByLabelText("Backup Url").fill("https://typed.example");
      await page.getByRole("button", { name: "Save" }).click();
      await expect.element(page.getByRole("button", { name: "Saving..." })).toBeDisabled();
      settle(false);
      await expect.element(page.getByRole("button", { name: "Saving..." })).not.toBeInTheDocument();

      await expect.element(page.getByLabelText("Backup Url")).toHaveValue("https://typed.example");
      expect(page.getByRole("button", { name: "Change address" }).elements()).toHaveLength(0);
    });

    it("sends a blank when the viewer empties a readable address they are changing", async () => {
      const onSave = await renderUnreadable(["url"]);

      await page.getByRole("button", { name: "Change address" }).click();
      const input = page.getByLabelText("Backup Url");
      await input.fill("h");
      await input.fill("");
      await expect.element(input).toHaveValue("");
      await page.getByRole("button", { name: "Save" }).click();

      await vi.waitFor(() => expect(onSave).toHaveBeenCalled());
      expect(onSave.mock.calls[0][0]).toEqual({
        backupUrl: "",
        pollingInterval: 300,
      });
    });

    it("shows only the locked reason on an address the viewer cannot change", async () => {
      await renderUnreadable(["backupUrl"], vi.fn(), ["backupUrl"]);

      await expect
        .element(page.getByTestId("address-backupUrl"))
        .toMatchTextContent("Nocturne cannot read the stored address.");
      await expect.element(page.getByTestId("locked-backupUrl")).toBeVisible();
      expect(page.getByTestId("unreadable-backupUrl").elements()).toHaveLength(0);
      expect(page.getByText("No address").elements()).toHaveLength(0);
      expect(page.getByRole("button", { name: "Clear address" }).elements()).toHaveLength(0);
      expect(page.getByLabelText("Backup Url").elements()).toHaveLength(0);
    });

    it("still leaves out a readable address the viewer did not change", async () => {
      const onSave = await renderUnreadable(["backupUrl"]);

      await expect.element(page.getByTestId("address-url")).toMatchTextContent("mine.example/…");
      await page.getByLabelText("Backup Url").fill("https://backup.example/new");
      await page.getByRole("button", { name: "Save" }).click();

      await vi.waitFor(() => expect(onSave).toHaveBeenCalled());
      expect(onSave.mock.calls[0][0]).not.toHaveProperty("url");
    });
  });

  describe("in setup", () => {
    const setupSchema = {
      type: "object",
      properties: {
        url: {
          type: "string",
          format: "uri",
          "x-address": true,
          "x-envVar": "CONNECT_NIGHTSCOUT_URL",
        },
        timezoneOffset: {
          type: "number",
          default: 0,
          "x-envVar": "CONNECT_NIGHTSCOUT_TIMEZONE_OFFSET",
        },
        glucoseProcessing: { type: "string", enum: ["Smoothed", "Unsmoothed"] },
        syncGlucose: { type: "boolean", default: true },
        maxCount: { type: "integer", default: 1000 },
        apiSecret: { type: "string", "x-secret": true },
      },
      secrets: ["apiSecret"],
    };

    it("shows only what connecting needs, with no environment names", async () => {
      await render(ConnectorConfigForm, {
        props: {
          storedConfiguration: {},
          schema: setupSchema,
          configuration: { url: "https://ns.example" },
          effectiveConfig: { timezoneOffset: 2 },
          variant: "setup",
          onSave: vi.fn(),
        },
      });

      await expect.element(page.getByText("URL", { exact: true })).toBeVisible();
      await expect.element(page.getByText("API secret")).toBeVisible();
      await expect.element(page.getByText("(optional)")).toBeVisible();
      await expect.element(page.getByText("Timezone offset")).not.toBeInTheDocument();
      await expect.element(page.getByText("Glucose processing")).not.toBeInTheDocument();
      await expect.element(page.getByText("Sync glucose")).not.toBeInTheDocument();
      await expect.element(page.getByText(/CONNECT_NIGHTSCOUT/)).not.toBeInTheDocument();
      expect(page.getByTestId("connector-credentials").elements()).toHaveLength(0);
    });

    it("does not call a required secret optional", async () => {
      await render(ConnectorConfigForm, {
        props: {
          storedConfiguration: {},
          schema: { ...setupSchema, required: ["apiSecret"] },
          configuration: {},
          variant: "setup",
          onSave: vi.fn(),
        },
      });

      await expect.element(page.getByText("API secret")).toBeVisible();
      await expect.element(page.getByText("(optional)")).not.toBeInTheDocument();
    });

    it("shows a required field of any category", async () => {
      await render(ConnectorConfigForm, {
        props: {
          storedConfiguration: {},
          schema: { ...setupSchema, required: ["maxCount"] },
          configuration: {},
          variant: "setup",
          onSave: vi.fn(),
        },
      });

      await expect.element(page.getByText("Max count")).toBeVisible();
    });

    it("offers the save before anything changes", async () => {
      const onSave = vi.fn().mockResolvedValue(true);
      await render(ConnectorConfigForm, {
        props: {
          storedConfiguration: {},
          schema: setupSchema,
          configuration: { url: "https://ns.example" },
          variant: "setup",
          saveLabel: "Start import",
          onSave,
        },
      });

      await page.getByRole("button", { name: "Start import" }).click();
      await vi.waitFor(() => expect(onSave).toHaveBeenCalled());
    });
  });

  describe("write-back beside an app that sends to both sites", () => {
    const warning = () =>
      page.getByText("Do not let an app send its data to both Nocturne and Nightscout", {
        exact: false,
      });

    async function renderForm(writeBackEnabled: boolean) {
      await render(ConnectorConfigForm, {
        props: {
          storedConfiguration: {},
          schema: {
            type: "object",
            properties: {
              writeBackEnabled: { type: "boolean", default: false, "x-sendsRecords": true },
              syncNotes: { type: "boolean", default: true },
            },
            secrets: [],
          },
          configuration: { writeBackEnabled, syncNotes: true },
          onSave: vi.fn(),
        },
      });
      await page.getByText("Advanced").click();
    }

    it("warns once while write-back is on", async () => {
      await renderForm(true);

      await expect.element(warning()).toBeVisible();
      expect(warning().elements()).toHaveLength(1);
    });

    it("says nothing while write-back is off", async () => {
      await renderForm(false);

      await expect.element(page.getByText("Enable write-back")).toBeVisible();
      expect(warning().elements()).toHaveLength(0);
    });
  });

  describe("write-back without a secret", () => {
    const writeBackSchema = {
      type: "object",
      properties: {
        apiSecret: { type: "string", default: "" },
        writeBackEnabled: {
          type: "boolean",
          default: false,
          "x-needsSecret": "apiSecret",
        },
        otherSecret: { type: "string", default: "" },
      },
      secrets: ["apiSecret", "otherSecret"],
    };

    async function renderForm(
      writeBackEnabled: boolean,
      extra: { secrets?: Record<string, string>; storedSecrets?: string[] } = {}
    ) {
      await render(ConnectorConfigForm, {
        props: {
          storedConfiguration: {},
          schema: writeBackSchema,
          configuration: { writeBackEnabled: writeBackEnabled },
          onSave: vi.fn(),
          ...extra,
        },
      });
      await page.getByText("Advanced").click();
    }

    it("says write-back needs a secret when it is on and the secret is blank", async () => {
      await renderForm(true);

      await expect
        .element(page.getByText("Write-back needs an API secret.", { exact: false }))
        .toBeVisible();
    });

    it("says nothing when write-back is off", async () => {
      await renderForm(false);

      expect(
        page.getByText("Write-back needs an API secret.", { exact: false }).elements()
      ).toHaveLength(0);
    });

    it("says nothing when that secret is stored", async () => {
      await renderForm(true, { storedSecrets: ["apiSecret"] });

      expect(
        page.getByText("Write-back needs an API secret.", { exact: false }).elements()
      ).toHaveLength(0);
    });

    it("still says it when only another secret is stored", async () => {
      await renderForm(true, { storedSecrets: ["otherSecret"] });

      await expect
        .element(page.getByText("Write-back needs an API secret.", { exact: false }))
        .toBeVisible();
    });

    it("says nothing once a secret is typed", async () => {
      await renderForm(true, { secrets: { apiSecret: "typed" } });

      expect(
        page.getByText("Write-back needs an API secret.", { exact: false }).elements()
      ).toHaveLength(0);
    });
  });

  describe("the people that an account follows", () => {
    const peopleSchema = {
      type: "object",
      properties: {
        username: { type: "string", "x-signsIn": true },
        password: { type: "string", "x-signsIn": true },
        patientId: { type: "string", "x-listsPeople": true },
        syncGlucose: { type: "boolean", default: true },
      },
      required: ["username", "password"],
      secrets: ["password"],
    };
    const followed = {
      supported: true,
      people: [
        { id: "patient-1", name: "Ada One", otherNames: ["Ada One"] },
        { id: "patient-2", name: "Bo Two", otherNames: ["Bo Two"] },
        { id: "patient-3" },
      ],
    };

    async function renderForm(extra: Record<string, unknown> = {}) {
      const onListPeople = vi.fn().mockResolvedValue(followed);
      const onSave = vi.fn().mockResolvedValue(true);
      const screen = await render(ConnectorConfigForm, {
        props: {
          connectorId: "librelinkup",
          storedConfiguration: {},
          schema: peopleSchema,
          configuration: { username: "me@example.com", patientId: "" },
          onListPeople,
          onSave,
          ...extra,
        },
      });
      return { onListPeople, onSave, rerender: screen.rerender };
    }

    const showPeople = page.getByRole("button", { name: "Show people" });
    const otherPerson = page.getByTestId("other-person-patientId");
    const patientField = () =>
      page.elementLocator(
        document.querySelector<HTMLInputElement>('[data-connector-field="patientId"] input')!
      );

    it("asks the service only after the button, and saves the person that is chosen", async () => {
      const { onListPeople, onSave } = await renderForm();
      expect(onListPeople).not.toHaveBeenCalled();

      await showPeople.click();
      await page.getByRole("radio", { name: "Bo Two" }).click();

      await expect.element(patientField()).toHaveValue("patient-2");
      await page.getByRole("button", { name: "Save" }).click();
      expect(onSave).toHaveBeenCalledWith(
        { username: "me@example.com", patientId: "patient-2" },
        {}
      );
    });

    it("signs in with the typed password, and not with the stored one", async () => {
      const { onListPeople } = await renderForm({
        secrets: { password: "typed" },
        storedSecrets: ["Password"],
      });

      await showPeople.click();

      expect(onListPeople).toHaveBeenCalledExactlyOnceWith({
        configuration: { username: "me@example.com" },
        secrets: { password: "typed" },
        storedSecrets: [],
      });
    });

    it("names the stored password when none is typed", async () => {
      const { onListPeople } = await renderForm({ storedSecrets: ["Password"] });

      await showPeople.click();

      expect(onListPeople).toHaveBeenCalledExactlyOnceWith({
        configuration: { username: "me@example.com" },
        secrets: {},
        storedSecrets: ["password"],
      });
    });

    it("marks the saved person, whatever the case of the ID", async () => {
      await renderForm({ configuration: { username: "me@example.com", patientId: "PATIENT-1 " } });

      await showPeople.click();

      await expect.element(page.getByRole("radio", { name: "Ada One" })).toBeChecked();
      await expect.element(page.getByTestId("people-not-followed")).not.toBeInTheDocument();
    });

    it("marks the person that the field names by full name, and does not call them another person", async () => {
      await renderForm({
        configuration: { username: "me@example.com", patientId: "bo  two" },
        hasStoredData: true,
      });

      await showPeople.click();
      await expect.element(page.getByRole("radio", { name: "Bo Two" })).toBeChecked();
      await expect.element(page.getByTestId("people-not-followed")).not.toBeInTheDocument();

      await page.getByRole("radio", { name: "Ada One" }).click();
      await expect.element(otherPerson).toBeVisible();
      await page.getByRole("radio", { name: "Bo Two" }).click();
      await expect.element(patientField()).toHaveValue("patient-2");
      await expect.element(otherPerson).not.toBeInTheDocument();
    });

    it("asks for a choice when two people have the name in the field, and then warns", async () => {
      await renderForm({
        configuration: { username: "me@example.com", patientId: "Bo Two" },
        hasStoredData: true,
        onListPeople: vi.fn().mockResolvedValue({
          supported: true,
          people: [...followed.people, { id: "patient-4", name: "Bo Two", otherNames: ["Bo Two"] }],
        }),
      });

      await showPeople.click();

      await expect.element(page.getByTestId("people-same-name")).toBeVisible();
      await expect.element(page.getByTestId("people-not-followed")).not.toBeInTheDocument();
      await page.getByRole("radio", { name: "Ada One" }).click();
      await expect.element(otherPerson).toMatchTextContent(/can belong to a different person/);
    });

    it("chooses nobody for an empty field, also when a person has no name", async () => {
      await renderForm();

      await showPeople.click();

      await expect.element(page.getByRole("radio", { name: "patient-3" })).not.toBeChecked();
      await expect.element(page.getByTestId("people-same-name")).not.toBeInTheDocument();
    });

    it("does not call a person another one when their name is typed in place of the ID", async () => {
      await renderForm({
        configuration: { username: "me@example.com", patientId: "patient-2" },
        hasStoredData: true,
      });
      await patientField().fill("Bo Two");
      await expect.element(otherPerson).toMatchTextContent(/can belong to a different person/);

      await showPeople.click();

      await expect.element(page.getByRole("radio", { name: "Bo Two" })).toBeChecked();
      await expect.element(otherPerson).not.toBeInTheDocument();
    });

    it("does not mark a person by a name that the sync does not know them by", async () => {
      await renderForm({
        configuration: { username: "me@example.com", patientId: "Ada One" },
        onListPeople: vi.fn().mockResolvedValue({
          supported: true,
          people: [{ id: "ada@example.com", name: "Ada One", otherNames: ["7"] }],
        }),
      });

      await showPeople.click();

      await expect.element(page.getByTestId("people-not-followed")).toBeVisible();
      await patientField().fill("7");
      await expect.element(page.getByRole("radio", { name: "Ada One" })).toBeChecked();
    });

    it("says when the account does not follow the saved person", async () => {
      await renderForm({ configuration: { username: "me@example.com", patientId: "gone" } });

      await showPeople.click();

      await expect.element(page.getByTestId("people-not-followed")).toBeVisible();
    });

    it("hides the list of an account that is no longer the one in the form", async () => {
      await renderForm();
      await showPeople.click();
      await expect.element(page.getByRole("radio", { name: "Ada One" })).toBeVisible();

      await page.getByRole("textbox").first().fill("other@example.com");

      await expect.element(page.getByRole("radio", { name: "Ada One" })).not.toBeInTheDocument();
      await expect.element(page.getByTestId("people-hidden")).toBeVisible();
    });

    it("keeps the list when a setting changes that has no part in the sign-in", async () => {
      const { onListPeople } = await renderForm();
      await showPeople.click();
      await expect.element(page.getByRole("radio", { name: "Ada One" })).toBeVisible();

      await page.getByRole("switch").click();

      await expect.element(page.getByText("You have unsaved changes")).toBeVisible();
      await expect.element(page.getByRole("radio", { name: "Ada One" })).toBeVisible();
      expect(onListPeople).toHaveBeenCalledOnce();
    });

    it("does not show an answer for sign-in details that changed while it was on its way", async () => {
      let answer: (value: unknown) => void = () => {};
      await renderForm({
        onListPeople: vi.fn(() => new Promise((resolve) => (answer = resolve))),
      });
      await showPeople.click();

      await page.getByRole("textbox").first().fill("other@example.com");
      answer(followed);

      await expect.element(page.getByTestId("people-hidden")).toBeVisible();
      await expect.element(page.getByRole("radio", { name: "Ada One" })).not.toBeInTheDocument();
    });

    it("says that an account follows nobody", async () => {
      await renderForm({
        onListPeople: vi.fn().mockResolvedValue({ supported: true, people: [] }),
      });

      await showPeople.click();

      await expect.element(page.getByTestId("people-none")).toBeVisible();
    });

    it("says why there is no list, and lets the person try again", async () => {
      const onListPeople = vi
        .fn()
        .mockResolvedValueOnce({ supported: true, signInNeeded: true })
        .mockRejectedValueOnce(new Error("offline"))
        .mockResolvedValueOnce(followed);
      await renderForm({ onListPeople });

      await showPeople.click();
      await expect
        .element(page.getByTestId("people-failure"))
        .toMatchTextContent(/Enter the username and password/);
      await showPeople.click();
      await expect
        .element(page.getByTestId("people-failure"))
        .toMatchTextContent(/could not get the list/);
      await showPeople.click();
      await expect.element(page.getByRole("radio", { name: "Ada One" })).toBeVisible();
      await expect.element(page.getByTestId("people-failure")).not.toBeInTheDocument();
    });

    it("asks for the username before it asks the service", async () => {
      const { onListPeople } = await renderForm({
        configuration: { patientId: "" },
        secrets: { password: "typed" },
      });

      await showPeople.click();

      await expect
        .element(page.getByTestId("people-failure"))
        .toMatchTextContent(/Enter the username and password/);
      expect(onListPeople).not.toHaveBeenCalled();
    });

    it("takes a username that the server sets", async () => {
      const { onListPeople } = await renderForm({
        configuration: { patientId: "" },
        effectiveConfig: { username: "server@example.com" },
        secrets: { password: "typed" },
      });

      await showPeople.click();

      await expect.element(page.getByRole("radio", { name: "Ada One" })).toBeVisible();
      expect(onListPeople).toHaveBeenCalledOnce();
    });

    it("offers no list for a property that does not name a person", async () => {
      await renderForm({
        schema: {
          ...peopleSchema,
          properties: { ...peopleSchema.properties, patientId: { type: "string" } },
        },
      });

      await expect.element(showPeople).not.toBeInTheDocument();
    });

    it("warns that the stored data is of the person before, also after the save", async () => {
      await renderForm({
        configuration: { username: "me@example.com", patientId: "patient-1" },
        hasStoredData: true,
      });
      await expect.element(otherPerson).not.toBeInTheDocument();

      await showPeople.click();
      await page.getByRole("radio", { name: "Bo Two" }).click();

      await expect.element(otherPerson).toMatchTextContent(/belongs to the person chosen before/);
      await expect.element(otherPerson).toMatchTextContent(/Save this change before/);
      await expect
        .element(otherPerson.getByRole("link", { name: "Delete synced data" }))
        .toHaveAttribute("href", "/settings/connectors/librelinkup#connector-danger-zone");

      await page.getByRole("button", { name: "Save" }).click();
      await expect.element(page.getByText("You have unsaved changes")).not.toBeInTheDocument();
      await expect.element(otherPerson).toBeVisible();
      await expect.element(otherPerson).not.toMatchTextContent(/Save this change before/);
    });

    it("does not call new data that of the person before once the old data is deleted", async () => {
      const { rerender } = await renderForm({
        configuration: { username: "me@example.com", patientId: "patient-1" },
        hasStoredData: true,
      });
      await patientField().fill("patient-2");
      await page.getByRole("button", { name: "Save" }).click();
      await expect.element(otherPerson).toBeVisible();

      // The parent binds the configuration, so it hands back the one that was saved.
      const configuration = { username: "me@example.com", patientId: "patient-2" };
      await rerender({ configuration, hasStoredData: false });
      await expect.element(otherPerson).not.toBeInTheDocument();
      await rerender({ configuration, hasStoredData: true });

      await expect.element(otherPerson).not.toBeInTheDocument();
      await patientField().fill("patient-1");
      await expect.element(otherPerson).toBeVisible();
    });

    it("does not take a save made before the data is known as the owner of that data", async () => {
      const { rerender } = await renderForm({
        configuration: { username: "me@example.com", patientId: "patient-1" },
      });
      await patientField().fill("patient-2");
      await page.getByRole("button", { name: "Save" }).click();
      await expect.element(page.getByText("You have unsaved changes")).not.toBeInTheDocument();

      await rerender({
        configuration: { username: "me@example.com", patientId: "patient-2" },
        hasStoredData: true,
      });

      await expect.element(otherPerson).toBeVisible();
    });

    it("does not claim to know whose the stored data is when nobody was chosen before", async () => {
      await renderForm({ hasStoredData: true });

      await patientField().fill("patient-2");

      await expect.element(otherPerson).toMatchTextContent(/can belong to a different person/);
    });

    it("does not warn when there is no stored data", async () => {
      await renderForm({
        configuration: { username: "me@example.com", patientId: "patient-1" },
        hasStoredData: false,
      });
      await patientField().fill("patient-2");
      await expect.element(page.getByText("You have unsaved changes")).toBeVisible();
      await expect.element(otherPerson).not.toBeInTheDocument();
    });

    it("does not warn when the same ID is typed in another case", async () => {
      await renderForm({
        configuration: { username: "me@example.com", patientId: "patient-1" },
        hasStoredData: true,
      });
      await patientField().fill("PATIENT-1");
      await expect.element(page.getByText("You have unsaved changes")).toBeVisible();
      await expect.element(otherPerson).not.toBeInTheDocument();
    });
  });
});
