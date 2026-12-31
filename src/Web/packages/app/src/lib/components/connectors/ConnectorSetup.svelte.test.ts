import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { page as pageState } from "$app/state";
import { describe, it, expect, beforeEach, afterEach, vi } from "vitest";

/** When each query answers: the mocks read this, so a test can make one arrive after the others. */
const loads = $state({
  permissions: true,
  configuration: "loaded" as "loaded" | "loading" | 404 | 500,
  status: "answered" as "answered" | "loading" | "reloading" | "failed",
  capabilities: "answered" as "answered" | "loading" | "reloading" | "failed",
  records: 0,
});

const calls = vi.hoisted(() => ({
  saved: 0,
  activated: 0,
  failActivation: false,
  refusal: undefined as unknown,
  toApprove: [] as string[],
  approved: [] as unknown[],
  request: undefined as Record<string, unknown> | undefined,
  people: undefined as unknown,
}));
const capabilities = vi.hoisted(() => ({
  supportsHistoricalSync: true,
  savedSecretStopsAt: undefined as string | undefined,
  savedSecretMakesNoCredential: false,
  adoptsSecret: false,
  noProfileCame: false,
}));
const stored = vi.hoisted(() => ({
  lockedKeys: [] as string[],
  configuration: { url: "https://old.example" } as Record<string, unknown>,
  address: false,
  noDefaults: false,
  listsPeople: false,
  records: 0,
}));
const secretsSave = vi.hoisted(() => ({
  withSecretField: false,
  result: {} as { secretAlreadyInUse?: boolean; secretInUseStopsAt?: string },
}));
const careLink = vi.hoisted(() => ({
  reportedName: undefined as string | undefined,
  typed: false,
}));
const status = vi.hoisted(() => ({ hasSecrets: false }));
const grant = vi.hoisted(() => ({
  scopes: ["tenant.settings"] as string[],
  refusedAsDemoSubject: false,
}));

vi.mock("#lib/api/generated/myPermissions.generated.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getMyPermissions: () =>
      remoteQuery(() => (loads.permissions ? { ...grant } : undefined), {
        loading: () => !loads.permissions,
      }),
  };
});

vi.mock("#lib/api/generated/configurations.generated.remote.js", async () => {
  const { remoteCommand, remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getAllConnectorStatus: () =>
      remoteQuery(
        () =>
          loads.status === "answered" || loads.status === "reloading"
            ? [{ connectorName: "nightscout", hasSecrets: status.hasSecrets }]
            : undefined,
        {
          loading: () => loads.status === "loading" || loads.status === "reloading",
          error: () =>
            loads.status === "failed" ? { status: 500, message: "Internal Error" } : undefined,
        }
      ),
    getSchema: () =>
      remoteQuery(() => ({
        type: "object",
        properties: {
          ...(careLink.reportedName ? { username: { type: "string", title: "Username" } } : {}),
          url: stored.address
            ? { type: "string", title: "URL", format: "uri", "x-address": true }
            : stored.noDefaults
              ? { type: "string", title: "URL" }
              : { type: "string", title: "URL", default: "https://old.example" },
          ...(stored.listsPeople ? { patientId: { type: "string", "x-listsPeople": true } } : {}),
          ...(stored.address ? { pollingInterval: { type: "integer", default: 300 } } : {}),
          ...(secretsSave.withSecretField
            ? { apiSecret: { type: "string", title: "API secret", "x-secret": true } }
            : {}),
        },
        ...(secretsSave.withSecretField ? { secrets: ["apiSecret"] } : {}),
      })),
    getConfiguration: () =>
      remoteQuery(
        () =>
          loads.configuration === "loaded"
            ? { configuration: stored.configuration, lockedKeys: stored.lockedKeys }
            : undefined,
        {
          refresh: () => {},
          loading: () => loads.configuration === "loading",
          error: () =>
            typeof loads.configuration === "number"
              ? {
                  status: loads.configuration,
                  message: loads.configuration === 404 ? "Not found" : "Internal Error",
                }
              : undefined,
        }
      ),
    getEffectiveConfiguration: () => remoteQuery(() => ({})),
    saveConfiguration: remoteCommand((arg) => {
      calls.saved++;
      const sent = arg as { request: Record<string, unknown>; approvedOrigins?: string[] };
      calls.request = sent.request;
      calls.approved.push(sent.approvedOrigins);
      if (calls.toApprove.some((origin) => !sent.approvedOrigins?.includes(origin))) {
        return Promise.reject({
          status: 400,
          body: {
            message: "English",
            code: "private_address_not_approved",
            origins: calls.toApprove,
          },
        });
      }
      return calls.refusal ? Promise.reject(calls.refusal) : Promise.resolve({});
    }),
    saveSecrets: remoteCommand(() => Promise.resolve(secretsSave.result)),
    getPeople: remoteCommand((arg) => {
      calls.people = arg;
      return Promise.resolve({ supported: true, people: [{ id: "patient-1", name: "Ada One" }] });
    }),
    setActive: remoteCommand(() => {
      calls.activated++;
      return calls.failActivation
        ? Promise.reject(new Error("activation failed"))
        : Promise.resolve({});
    }),
    deleteConfiguration: remoteCommand(() => Promise.resolve({})),
  };
});

vi.mock("#lib/api/generated/services.generated.remote.js", async () => {
  const { remoteCommand, remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getServicesOverview: () =>
      remoteQuery(() => ({
        availableConnectors: [
          { id: "nightscout", name: "Nightscout" },
          { id: "carelink", name: "CareLink" },
          { id: "mylife", name: "MyLife" },
          { id: "tidepool", name: "Tidepool" },
        ],
      })),
    getConnectorCapabilities: () =>
      remoteQuery(
        () =>
          loads.capabilities === "answered" || loads.capabilities === "reloading"
            ? {
                supportedDataTypes: ["Glucose", "Treatments"],
                supportsHistoricalSync: capabilities.supportsHistoricalSync,
                historyReach: { unit: "Months", amount: 6 },
                supportsManualSync: false,
                savedSecretStopsAt: capabilities.savedSecretStopsAt,
                savedSecretMakesNoCredential: capabilities.savedSecretMakesNoCredential,
                adoptsSecret: capabilities.adoptsSecret,
                noProfileCame: capabilities.noProfileCame,
              }
            : undefined,
        { loading: () => loads.capabilities === "loading" || loads.capabilities === "reloading" }
      ),
    getConnectorDataSummary: () =>
      remoteQuery(() => ({ total: loads.records }), {
        refresh: () => {
          loads.records = stored.records;
        },
      }),
    deleteConnectorData: remoteCommand(() => Promise.resolve({})),
  };
});

vi.mock("#lib/api/generated/careLinkConnects.generated.remote.js", async () => {
  const { remoteCommand } = await import("#lib/test-stubs/remote-resource.js");
  return {
    start: remoteCommand(() => Promise.resolve({ authorizeUrl: "about:blank", state: "s" })),
    complete: remoteCommand(() =>
      Promise.resolve({
        success: false,
        confirmationRequired: true,
        username: careLink.typed ? null : (careLink.reportedName ?? "new-account"),
      })
    ),
    confirm: remoteCommand(() =>
      Promise.resolve({
        connected: true,
        username: careLink.reportedName ?? "new-account",
        country: careLink.reportedName ? "AU" : "US",
      })
    ),
    desktopToken: remoteCommand(() =>
      Promise.resolve({ linkCode: "nocturne-connect://link", expiresInSeconds: 600 })
    ),
  };
});

import ConnectorSetup from "./ConnectorSetup.svelte";

const CARETAKER = [
  "glucose.read",
  "treatments.readwrite",
  "devices.read",
  "food.read",
  "heartrate.read",
  "stepcount.read",
  "sleep.read",
  "reports.read",
  "therapy.read",
  "alerts.readwrite",
  "connectors.readwrite",
  "device.notify",
  "device.actuate",
];
const VIEWER = ["glucose.read", "reports.read", "device.notify", "device.actuate"];

async function save(primaryAction: "save-and-finish" | "save-only") {
  const onComplete = vi.fn();

  await render(ConnectorSetup, {
    props: { connectorId: "nightscout", primaryAction, onComplete },
  });

  await page.getByRole("textbox").first().fill("https://new.example");
  await page.getByRole("button", { name: "Save" }).click();
  await expect.poll(() => calls.saved).toBe(1);

  return onComplete;
}

describe("ConnectorSetup", () => {
  beforeEach(() => {
    calls.saved = 0;
    calls.activated = 0;
    calls.failActivation = false;
    calls.refusal = undefined;
    calls.toApprove = [];
    calls.approved = [];
    calls.request = undefined;
    status.hasSecrets = false;
    careLink.reportedName = undefined;
    careLink.typed = false;
    pageState.data = {};
    grant.scopes = ["tenant.settings"];
    grant.refusedAsDemoSubject = false;
    capabilities.supportsHistoricalSync = true;
    capabilities.savedSecretStopsAt = undefined;
    capabilities.savedSecretMakesNoCredential = false;
    capabilities.noProfileCame = false;
    stored.lockedKeys = [];
    stored.configuration = { url: "https://old.example" };
    stored.address = false;
    stored.noDefaults = false;
    stored.listsPeople = false;
    stored.records = 0;
    loads.records = 0;
    calls.people = undefined;
    loads.permissions = true;
    loads.configuration = "loaded";
    loads.status = "answered";
    loads.capabilities = "answered";
    capabilities.adoptsSecret = false;
    secretsSave.result = {};
    secretsSave.withSecretField = false;
  });

  it("says when the credential that already holds a saved secret stops, in place of the promise", async () => {
    capabilities.savedSecretStopsAt = "2026-12-20T00:00:00Z";
    secretsSave.withSecretField = true;
    secretsSave.result = { secretAlreadyInUse: true, secretInUseStopsAt: "2026-12-02T00:00:00Z" };
    await render(ConnectorSetup, {
      props: { connectorId: "nightscout", primaryAction: "save-only" },
    });

    await page.getByRole("textbox").first().fill("https://new.example");
    await page
      .getByPlaceholder("Enter to update (leave blank to keep current)")
      .fill("the-site-secret");
    await page.getByRole("button", { name: "Save" }).click();

    await expect
      .element(page.getByTestId("connector-secret-in-use"))
      .toMatchTextContent(/^This secret is already in use\. It stops on .+\.$/);
    expect(page.getByTestId("connector-secret-stops").elements()).toHaveLength(0);
  });

  it("says nothing new when the credential that already holds the secret does not stop", async () => {
    capabilities.savedSecretStopsAt = "2026-12-20T00:00:00Z";
    secretsSave.withSecretField = true;
    secretsSave.result = { secretAlreadyInUse: true };
    await render(ConnectorSetup, {
      props: { connectorId: "nightscout", primaryAction: "save-only" },
    });

    await page.getByRole("textbox").first().fill("https://new.example");
    await page
      .getByPlaceholder("Enter to update (leave blank to keep current)")
      .fill("the-site-secret");
    await page.getByRole("button", { name: "Save" }).click();
    await expect.poll(() => calls.saved).toBe(1);

    await expect.element(page.getByTestId("connector-secret-stops")).toBeVisible();
    expect(page.getByTestId("connector-secret-in-use").elements()).toHaveLength(0);
  });

  it("tells a member whose access ends that a saved secret stops then, before they save", async () => {
    capabilities.savedSecretStopsAt = "2026-12-02T00:00:00Z";
    await render(ConnectorSetup, {
      props: { connectorId: "nightscout", primaryAction: "save-only" },
    });

    await expect
      .element(page.getByTestId("connector-secret-stops"))
      .toMatchTextContent(/^Your access ends on .+\. This credential stops then\.$/);
    await expect.element(page.getByRole("textbox").first()).toBeVisible();
  });

  it("says nothing about a stop when the API gives none", async () => {
    await render(ConnectorSetup, {
      props: { connectorId: "nightscout", primaryAction: "save-only" },
    });

    await expect.element(page.getByRole("textbox").first()).toBeVisible();
    expect(page.getByTestId("connector-secret-stops").elements()).toHaveLength(0);
  });

  it("shows a stored configuration it has just loaded as saved", async () => {
    stored.configuration = { url: "https://mine.example" };
    await render(ConnectorSetup, {
      props: { connectorId: "nightscout", primaryAction: "save-only" },
    });

    await expect.element(page.getByRole("textbox").first()).toHaveValue("https://mine.example");
    expect(page.getByText("You have unsaved changes").elements()).toHaveLength(0);
  });

  it("offers the save for the first edit when nothing is stored and the schema has no defaults", async () => {
    stored.configuration = {};
    stored.noDefaults = true;
    await render(ConnectorSetup, {
      props: { connectorId: "nightscout", primaryAction: "save-only" },
    });

    await page.getByRole("textbox").first().fill("https://new.example");
    await page.getByRole("button", { name: "Save" }).click();

    await expect.poll(() => calls.saved).toBe(1);
    expect(calls.request).toEqual({ url: "https://new.example" });
  });

  it("waits for the stored configuration when the permissions arrive after the schema", async () => {
    stored.configuration = { url: "https://mine.example" };
    loads.permissions = false;
    await render(ConnectorSetup, {
      props: { connectorId: "nightscout", primaryAction: "save-only" },
    });

    loads.permissions = true;

    await expect.element(page.getByRole("textbox").first()).toHaveValue("https://mine.example");
    expect(page.getByText("You have unsaved changes").elements()).toHaveLength(0);
  });

  it("shows the form only once the stored configuration has loaded", async () => {
    stored.configuration = { url: "https://mine.example" };
    loads.configuration = "loading";
    await render(ConnectorSetup, {
      props: { connectorId: "nightscout", primaryAction: "save-only" },
    });

    await expect.element(page.getByRole("heading", { name: "Nightscout" })).toBeVisible();
    expect(page.getByRole("textbox").elements()).toHaveLength(0);

    loads.configuration = "loaded";

    await expect.element(page.getByRole("textbox").first()).toHaveValue("https://mine.example");
    expect(page.getByText("You have unsaved changes").elements()).toHaveLength(0);
  });

  it("starts from the schema defaults when nothing is stored", async () => {
    loads.configuration = 404;
    await render(ConnectorSetup, {
      props: { connectorId: "nightscout", primaryAction: "save-only" },
    });

    await expect.element(page.getByRole("textbox").first()).toHaveValue("https://old.example");
  });

  it("offers no form when the stored configuration fails to load", async () => {
    loads.configuration = 500;
    await render(ConnectorSetup, {
      props: { connectorId: "nightscout", primaryAction: "save-only" },
    });

    await expect.element(page.getByText("Failed to load connector configuration")).toBeVisible();
    expect(page.getByRole("textbox").elements()).toHaveLength(0);
  });

  it("hands the setup wizard back its flow once the save succeeds", async () => {
    const onComplete = await save("save-and-finish");

    await expect.poll(() => calls.activated).toBe(1);
    expect(onComplete).toHaveBeenCalledTimes(1);
  });

  it("does not report completion when activation fails", async () => {
    calls.failActivation = true;
    const onComplete = await save("save-and-finish");

    await expect.poll(() => calls.activated).toBe(1);
    expect(onComplete).not.toHaveBeenCalled();
  });

  describe("a private address that the server wants approved", () => {
    it("is named by its host, asked about once, and approved by its origin", async () => {
      calls.toApprove = ["http://192.168.1.20:1337"];
      const onComplete = await save("save-and-finish");

      const dialog = page.getByRole("alertdialog", { name: "Allow a private address?" });
      await expect
        .element(dialog.getByTestId("private-addresses"))
        .toMatchTextContent("192.168.1.20:1337");
      expect(calls.activated).toBe(0);
      await dialog.getByRole("button", { name: "Allow and save" }).click();

      await expect.poll(() => calls.activated).toBe(1);
      expect(calls.approved).toEqual([undefined, ["http://192.168.1.20:1337"]]);
      expect(calls.request).toEqual({ url: "https://new.example" });
      expect(onComplete).toHaveBeenCalledTimes(1);
      await expect.element(dialog).not.toBeInTheDocument();
    });

    it("is not saved when the answer is no, and what was typed stays", async () => {
      calls.toApprove = ["http://192.168.1.20:1337"];
      const onComplete = await save("save-and-finish");

      await page.getByRole("alertdialog").getByRole("button", { name: "Cancel" }).click();

      await expect.element(page.getByText("Nocturne did not save the connector.")).toBeVisible();
      expect(calls.saved).toBe(1);
      expect(calls.activated).toBe(0);
      expect(onComplete).not.toHaveBeenCalled();
      await expect.element(page.getByRole("textbox").first()).toHaveValue("https://new.example");
    });
  });

  it("puts each refused field's message under that field", async () => {
    calls.refusal = {
      status: 400,
      body: {
        message: "Field 'url' must be an http or https URL",
        fields: { url: ["Field 'url' must be an http or https URL"] },
      },
    };
    await render(ConnectorSetup, {
      props: { connectorId: "nightscout", primaryAction: "save-only" },
    });

    await page.getByRole("textbox").first().fill("ftp://new.example");
    await page.getByRole("button", { name: "Save" }).click();

    await expect
      .element(page.getByTestId("field-error-url"))
      .toMatchTextContent("Field 'url' must be an http or https URL");
  });

  it("keeps the user on the form when managing an existing connector", async () => {
    const onComplete = await save("save-only");

    expect(calls.activated).toBe(0);
    expect(onComplete).not.toHaveBeenCalled();
  });

  describe("controls", () => {
    async function renderManaged() {
      await render(ConnectorSetup, {
        props: { connectorId: "nightscout", showToggle: true },
      });
    }

    async function expectReadOnly() {
      await expect.element(page.getByTestId("connector-read-only")).toBeVisible();
      expect(page.getByRole("switch").elements()).toHaveLength(0);
      expect(page.getByRole("textbox").elements()).toHaveLength(0);
      expect(page.getByRole("button", { name: "Save" }).elements()).toHaveLength(0);
    }

    it("offers the form and the enable switch to a member holding tenant.settings", async () => {
      await renderManaged();

      await expect.element(page.getByRole("switch")).toBeVisible();
      await expect.element(page.getByRole("textbox").first()).toBeVisible();
      expect(page.getByTestId("connector-read-only").elements()).toHaveLength(0);
    });

    it("shows a viewer no form and no switch", async () => {
      grant.scopes = VIEWER;
      await renderManaged();

      await expectReadOnly();
    });

    it("offers the form and the enable switch to a caretaker, who sets up data sources", async () => {
      grant.scopes = CARETAKER;
      await renderManaged();

      await expect.element(page.getByRole("switch")).toBeVisible();
      await expect.element(page.getByRole("textbox").first()).toBeVisible();
      expect(page.getByTestId("connector-read-only").elements()).toHaveLength(0);
    });

    it("shows the demo visitor no form and no switch despite its tenant.settings", async () => {
      grant.refusedAsDemoSubject = true;
      await renderManaged();

      await expectReadOnly();
    });
  });

  describe("status messages", () => {
    afterEach(() => {
      vi.useRealTimers();
    });

    it("keeps a newer message for its full time when an earlier message's timer runs out", async () => {
      vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
      await render(ConnectorSetup, {
        props: { connectorId: "nightscout", showToggle: true, primaryAction: "save-only" },
      });

      await page.getByRole("textbox").first().fill("https://new.example");
      await page.getByRole("button", { name: "Save" }).click();
      await expect.element(page.getByText("Configuration saved")).toBeVisible();

      await vi.advanceTimersByTimeAsync(4000);
      await page.getByRole("switch").click();
      await expect.element(page.getByText("Connector enabled")).toBeVisible();

      await vi.advanceTimersByTimeAsync(1500);
      await expect.element(page.getByText("Connector enabled")).toBeVisible();

      await vi.advanceTimersByTimeAsync(3600);
      await expect.element(page.getByText("Connector enabled")).not.toBeInTheDocument();
    });

    it("keeps a failed save's message past an earlier message's timer", async () => {
      vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
      await render(ConnectorSetup, {
        props: { connectorId: "nightscout", showToggle: true, primaryAction: "save-only" },
      });

      await page.getByRole("switch").click();
      await expect.element(page.getByText("Connector enabled")).toBeVisible();

      await vi.advanceTimersByTimeAsync(2000);
      calls.refusal = { status: 500, body: { message: "Internal Error" } };
      await page.getByRole("textbox").first().fill("https://new.example");
      await page.getByRole("button", { name: "Save" }).click();
      await expect.element(page.getByText("Failed to save configuration")).toBeVisible();

      await vi.advanceTimersByTimeAsync(4000);
      await expect.element(page.getByText("Failed to save configuration")).toBeVisible();
    });
  });

  describe("a caller who sets up data sources but cannot manage settings", () => {
    it("is told before the save that a Nightscout secret makes no API secret for uploaders", async () => {
      grant.scopes = CARETAKER;
      capabilities.savedSecretMakesNoCredential = true;
      await render(ConnectorSetup, {
        props: { connectorId: "nightscout", primaryAction: "save-only" },
      });

      await expect
        .element(page.getByTestId("connector-secret-makes-no-credential"))
        .toMatchTextContent(
          "Saving a Nightscout API secret here does not create an API secret for uploaders."
        );
    });

    it("is not told so when the API says the secret makes a credential", async () => {
      await render(ConnectorSetup, {
        props: { connectorId: "nightscout", primaryAction: "save-only" },
      });

      await expect.element(page.getByRole("textbox").first()).toBeVisible();
      expect(page.getByTestId("connector-secret-makes-no-credential").elements()).toHaveLength(0);
    });

    it("cannot change a destination the API locks, and is told why", async () => {
      grant.scopes = CARETAKER;
      stored.lockedKeys = ["url"];
      stored.address = true;
      stored.configuration = { url: "mine.example/…" };
      await render(ConnectorSetup, {
        props: { connectorId: "nightscout", primaryAction: "save-only" },
      });

      await expect.element(page.getByTestId("address-url")).toMatchTextContent("mine.example/…");
      await expect.element(page.getByTestId("locked-url")).toBeVisible();
      expect(page.getByRole("button", { name: "Change address" }).elements()).toHaveLength(0);
    });

    it("may change a destination the API does not lock", async () => {
      stored.address = true;
      stored.configuration = { url: "mine.example/…" };
      await render(ConnectorSetup, {
        props: { connectorId: "nightscout", primaryAction: "save-only" },
      });

      await expect.element(page.getByRole("button", { name: "Change address" })).toBeEnabled();
      expect(page.getByTestId("locked-url").elements()).toHaveLength(0);
    });

    it.each([
      ["a Caretaker", CARETAKER],
      ["a settings holder", ["tenant.settings"]],
    ])("gets the CareLink sign-in as %s", async (_, scopes) => {
      grant.scopes = scopes;
      await render(ConnectorSetup, {
        props: { connectorId: "carelink", primaryAction: "save-only" },
      });

      await expect.element(page.getByRole("button", { name: "Connect CareLink" })).toBeVisible();
      await expect.element(page.getByRole("button", { name: "Generate link code" })).toBeVisible();
    });

    it("gets no CareLink sign-in without the right to set up data sources", async () => {
      grant.scopes = VIEWER;
      await render(ConnectorSetup, {
        props: { connectorId: "carelink", primaryAction: "save-only" },
      });

      await expect.element(page.getByTestId("connector-read-only")).toBeVisible();
      expect(page.getByRole("button", { name: "Connect CareLink" }).elements()).toHaveLength(0);
    });

    it("takes the account the desktop app signed in, and keeps an edit of another field", async () => {
      grant.scopes = CARETAKER;
      stored.configuration = { url: "https://a.example", server: "EU", username: "old-account" };
      await render(ConnectorSetup, {
        props: { connectorId: "carelink", primaryAction: "save-only" },
      });
      await page.getByRole("button", { name: "Generate link code" }).click();
      await expect.element(page.getByText("nocturne-connect://link")).toBeVisible();
      await page.getByRole("textbox").first().fill("https://b.example");

      stored.configuration = { url: "https://a.example", server: "US", username: "new-account" };
      window.dispatchEvent(new Event("focus"));
      await new Promise((resolve) => setTimeout(resolve, 50));
      await page.getByRole("button", { name: "Save" }).click();
      await expect.poll(() => calls.saved).toBe(1);

      expect(calls.request).toMatchObject({
        url: "https://b.example",
        server: "US",
        username: "new-account",
      });
    });

    it("cancels no further back than the account the desktop app signed in", async () => {
      stored.configuration = { url: "https://a.example", server: "EU", username: "old-account" };
      await render(ConnectorSetup, {
        props: { connectorId: "carelink", primaryAction: "save-only" },
      });
      await page.getByRole("button", { name: "Generate link code" }).click();
      await expect.element(page.getByText("nocturne-connect://link")).toBeVisible();

      stored.configuration = { url: "https://a.example", server: "US", username: "new-account" };
      window.dispatchEvent(new Event("focus"));
      await new Promise((resolve) => setTimeout(resolve, 50));
      const url = page.getByRole("textbox").first();
      await url.fill("https://b.example");
      await page.getByRole("button", { name: "Cancel" }).click();
      await url.fill("https://c.example");
      await page.getByRole("button", { name: "Save" }).click();

      await expect.poll(() => calls.request?.username).toBe("new-account");
      expect(calls.request?.server).toBe("US");
    });

    it("saves the confirmed CareLink account over the one the form held", async ({
      onTestFinished,
    }) => {
      const open = vi.spyOn(window, "open").mockReturnValue(null);
      onTestFinished(() => open.mockRestore());
      grant.scopes = CARETAKER;
      stored.configuration = {
        url: "https://a.example",
        server: "EU",
        username: "old-account",
        countryCode: "gb",
      };
      await render(ConnectorSetup, {
        props: { connectorId: "carelink", primaryAction: "save-only" },
      });

      await page.getByRole("button", { name: "US", exact: true }).click();
      await page.getByRole("button", { name: "Connect CareLink" }).click();
      await page.getByLabelText("Paste the copied link (or just the code)").fill("abc123");
      await page.getByRole("button", { name: "Finish connecting" }).click();
      await page.getByRole("button", { name: "Yes, use this account" }).click();
      await expect.element(page.getByText("CareLink connected.")).toBeVisible();

      await page.getByRole("textbox").first().fill("https://b.example");
      await page.getByRole("button", { name: "Save" }).click();
      await expect.poll(() => calls.saved).toBe(1);

      expect(calls.request).toEqual({
        url: "https://b.example",
        server: "US",
        username: "new-account",
        countryCode: "us",
      });
    });
  });

  describe("a stored address", () => {
    beforeEach(() => {
      stored.address = true;
      stored.configuration = { url: "mine.example/…", pollingInterval: 300 };
    });

    it("is shown as the API shows it, and a save leaves it out", async () => {
      await render(ConnectorSetup, {
        props: { connectorId: "nightscout", primaryAction: "save-only" },
      });

      await expect.element(page.getByTestId("address-url")).toMatchTextContent("mine.example/…");
      await expect.element(page.getByRole("button", { name: "Change address" })).toBeVisible();
      expect(page.getByRole("textbox").elements()).toHaveLength(0);

      await page.getByRole("spinbutton").fill("500");
      await page.getByRole("button", { name: "Save" }).click();
      await expect.poll(() => calls.saved).toBe(1);

      expect(calls.request).toEqual({ pollingInterval: 500 });
    });

    it("is sent as typed once the viewer presses Change address", async () => {
      await render(ConnectorSetup, {
        props: { connectorId: "nightscout", primaryAction: "save-only" },
      });

      await page.getByRole("button", { name: "Change address" }).click();
      const input = page.getByRole("textbox", { name: "URL" });
      await expect.element(input).toHaveValue("");
      await input.fill("https://new.example/ns");
      await page.getByRole("button", { name: "Save" }).click();
      await expect.poll(() => calls.saved).toBe(1);

      expect(calls.request).toEqual({ url: "https://new.example/ns", pollingInterval: 300 });
    });

    it("is left out again once the viewer keeps the current address", async () => {
      await render(ConnectorSetup, {
        props: { connectorId: "nightscout", primaryAction: "save-only" },
      });

      await page.getByRole("button", { name: "Change address" }).click();
      await page.getByRole("textbox", { name: "URL" }).fill("https://new.example/ns");
      await page.getByRole("button", { name: "Keep current address" }).click();
      await expect.element(page.getByTestId("address-url")).toMatchTextContent("mine.example/…");

      await page.getByRole("spinbutton").fill("500");
      await page.getByRole("button", { name: "Save" }).click();
      await expect.poll(() => calls.saved).toBe(1);

      expect(calls.request).toEqual({ pollingInterval: 500 });
    });
  });

  it("asks for the people of the connector it shows", async () => {
    stored.listsPeople = true;
    await render(ConnectorSetup, { props: { connectorId: "nightscout" } });

    await page.getByRole("button", { name: "Show people" }).click();

    await expect.element(page.getByRole("radio", { name: "Ada One" })).toBeVisible();
    expect(calls.people).toMatchObject({
      connectorName: "nightscout",
      request: { configuration: {}, storedSecrets: [] },
    });
  });

  it.each([
    [0, false],
    [3, true],
  ])("with %i stored records, warns about another person: %s", async (records, warns) => {
    stored.listsPeople = true;
    loads.records = records;
    await render(ConnectorSetup, { props: { connectorId: "nightscout" } });

    await page.getByRole("button", { name: "Show people" }).click();
    await page.getByRole("radio", { name: "Ada One" }).click();

    await expect.element(page.getByRole("radio", { name: "Ada One" })).toBeChecked();
    expect(page.getByTestId("other-person-patientId").query() !== null).toBe(warns);
  });

  it("warns about another person when a sync stored data after the page opened", async () => {
    stored.listsPeople = true;
    stored.configuration = { url: "https://old.example", patientId: "patient-0" };
    await render(ConnectorSetup, { props: { connectorId: "nightscout" } });
    await page.getByRole("button", { name: "Show people" }).click();
    await page.getByRole("radio", { name: "Ada One" }).click();
    await expect.element(page.getByTestId("other-person-patientId")).not.toBeInTheDocument();

    stored.records = 3;
    await page.getByRole("button", { name: "Save", exact: true }).click();

    await expect.element(page.getByText("Configuration saved")).toBeVisible();
    await expect.element(page.getByTestId("other-person-patientId")).toBeVisible();
  });

  it("lists what the connector can sync when capabilities are shown", async () => {
    await render(ConnectorSetup, {
      props: { connectorId: "nightscout", showCapabilities: true },
    });

    await expect.element(page.getByText("Sync capabilities")).toBeVisible();
    await expect.element(page.getByText("Glucose", { exact: true })).toBeVisible();
    await expect.element(page.getByText("Treatments", { exact: true })).toBeVisible();
    await expect.element(page.getByText("Supported", { exact: true })).toBeVisible();
    await expect.element(page.getByText("Disabled", { exact: true })).toBeVisible();
    await expect
      .element(page.getByText("A date range with no start date gets the last 6 months of data."))
      .toBeVisible();
  });

  it("states no reach for a connector without historical sync", async () => {
    capabilities.supportsHistoricalSync = false;

    await render(ConnectorSetup, {
      props: { connectorId: "nightscout", showCapabilities: true },
    });

    await expect.element(page.getByText("Not supported", { exact: true })).toBeVisible();
    expect(page.getByText("A date range with no start date").elements()).toHaveLength(0);
  });

  describe("on a handed-off session", () => {
    beforeEach(() => {
      pageState.data = { isHandedOffSession: true };
      capabilities.adoptsSecret = true;
    });

    it("shows the sign-in gate in place of save for a Nightscout connector with no stored secret", async () => {
      await render(ConnectorSetup, {
        props: { connectorId: "nightscout", primaryAction: "save-only" },
      });

      await expect.element(page.getByTestId("sign-in-gate")).toBeVisible();
      expect(page.getByRole("textbox").elements()).toHaveLength(0);
      expect(page.getByRole("button", { name: "Save" }).elements()).toHaveLength(0);
    });

    it("shows neither the gate nor the form until the status answers", async () => {
      loads.status = "loading";
      await render(ConnectorSetup, {
        props: { connectorId: "nightscout", primaryAction: "save-only" },
      });

      await new Promise((resolve) => setTimeout(resolve, 50));
      expect(page.getByTestId("sign-in-gate").elements()).toHaveLength(0);
      expect(page.getByRole("textbox").elements()).toHaveLength(0);

      loads.status = "answered";
      await expect.element(page.getByTestId("sign-in-gate")).toBeVisible();
    });

    it("shows the form when the status failed, so the person is not stuck", async () => {
      loads.status = "failed";
      await render(ConnectorSetup, {
        props: { connectorId: "nightscout", primaryAction: "save-only" },
      });

      await expect.element(page.getByRole("textbox").first()).toBeVisible();
      expect(page.getByTestId("sign-in-gate").elements()).toHaveLength(0);
    });

    it("shows the form when a secret is already stored", async () => {
      status.hasSecrets = true;
      await render(ConnectorSetup, {
        props: { connectorId: "nightscout", primaryAction: "save-only" },
      });

      await expect.element(page.getByRole("textbox").first()).toBeVisible();
      expect(page.getByTestId("sign-in-gate").elements()).toHaveLength(0);
    });

    it("gates any connector the server says adopts a saved secret, by its own name", async () => {
      await render(ConnectorSetup, {
        props: { connectorId: "carelink", primaryAction: "save-only" },
      });

      await expect.element(page.getByText("Sign in again to connect CareLink.")).toBeVisible();
      expect(page.getByRole("textbox").elements()).toHaveLength(0);
    });

    it("shows the form for a connector the server says adopts no saved secret", async () => {
      capabilities.adoptsSecret = false;
      await render(ConnectorSetup, {
        props: { connectorId: "nightscout", primaryAction: "save-only" },
      });

      await expect.element(page.getByRole("textbox").first()).toBeVisible();
      expect(page.getByTestId("sign-in-gate").elements()).toHaveLength(0);
    });

    it("shows neither the gate nor the form until the capabilities answer", async () => {
      loads.capabilities = "loading";
      await render(ConnectorSetup, {
        props: { connectorId: "nightscout", primaryAction: "save-only" },
      });

      await new Promise((resolve) => setTimeout(resolve, 50));
      expect(page.getByTestId("sign-in-gate").elements()).toHaveLength(0);
      expect(page.getByRole("textbox").elements()).toHaveLength(0);

      loads.capabilities = "answered";
      await expect.element(page.getByTestId("sign-in-gate")).toBeVisible();
    });

    it("shows the form when the capabilities failed, so the person is not stuck", async () => {
      loads.capabilities = "failed";
      await render(ConnectorSetup, {
        props: { connectorId: "nightscout", primaryAction: "save-only" },
      });

      await expect.element(page.getByRole("textbox").first()).toBeVisible();
      expect(page.getByTestId("sign-in-gate").elements()).toHaveLength(0);
    });

    it.each([
      [
        "capabilities",
        () => {
          loads.capabilities = "reloading";
          capabilities.adoptsSecret = false;
        },
      ],
      [
        "status",
        () => {
          loads.status = "reloading";
          status.hasSecrets = true;
        },
      ],
    ])("keeps the form on screen while the %s reload", async (_query, reload) => {
      reload();
      await render(ConnectorSetup, {
        props: { connectorId: "nightscout", primaryAction: "save-only" },
      });

      await expect.element(page.getByRole("textbox").first()).toBeVisible();
    });

    it("shows the form while the status loads for a connector that adopts no saved secret", async () => {
      capabilities.adoptsSecret = false;
      loads.status = "loading";
      await render(ConnectorSetup, {
        props: { connectorId: "nightscout", primaryAction: "save-only" },
      });

      await expect.element(page.getByRole("textbox").first()).toBeVisible();
    });
  });

  it("shows no gate for a connector that adopts a saved secret on an ordinary session", async () => {
    capabilities.adoptsSecret = true;
    await render(ConnectorSetup, {
      props: { connectorId: "nightscout", primaryAction: "save-only" },
    });

    await expect.element(page.getByRole("textbox").first()).toBeVisible();
    expect(page.getByTestId("sign-in-gate").elements()).toHaveLength(0);
  });

  describe("after the CareLink sign-in", () => {
    const usernameField = () =>
      page.getByTestId("connector-credentials").getByRole("textbox").first();

    async function signInOver(
      entered: string,
      primaryAction: "save-and-finish" | "save-only" = "save-only"
    ) {
      careLink.reportedName = "user-a1";
      secretsSave.withSecretField = true;
      vi.spyOn(window, "open").mockReturnValue(null);
      await render(ConnectorSetup, {
        props: { connectorId: "carelink", primaryAction },
      });
      const username = usernameField();
      await username.fill(entered);
      await page.getByRole("button", { name: "Connect CareLink" }).click();
      await page.getByLabelText("Paste the copied link (or just the code)").fill("abc123");
      await page.getByRole("button", { name: "Finish connecting" }).click();
      if (careLink.typed) await page.getByLabelText("CareLink account name").fill("user-a1");
      await page.getByRole("button", { name: "Yes, use this account" }).click();
      await expect.element(username).toHaveValue("user-a1");
    }

    afterEach(() => vi.restoreAllMocks());

    it("shows the name CareLink reports over a typed one, says so, and saves it", async () => {
      stored.configuration = {};
      await signInOver("someone@example.com");

      const note = page.getByTestId("carelink-name-replaced");
      await expect
        .element(note)
        .toHaveTextContent("CareLink gave this username. It replaces the name that you entered.");

      await page.getByRole("textbox").first().fill("https://new.example");
      await page.getByRole("button", { name: "Save" }).click();
      await expect.poll(() => calls.request?.username).toBe("user-a1");
      await expect.element(note).not.toBeInTheDocument();
    });

    it("does not say that CareLink gave a name that the person typed", async () => {
      careLink.typed = true;
      await signInOver("someone@example.com");

      expect(page.getByTestId("carelink-name-replaced").elements()).toHaveLength(0);
    });

    it("cancels no further back than what the sign-in stored", async () => {
      stored.configuration = {};
      await signInOver("someone@example.com");
      await expect.element(page.getByText("You have unsaved changes")).not.toBeInTheDocument();

      const url = page.getByRole("textbox").first();
      await url.fill("https://new.example");
      await page.getByRole("button", { name: "Cancel" }).click();

      await expect.element(url).toHaveValue("https://old.example");
      await expect.element(usernameField()).toHaveValue("user-a1");
    });

    it("saves the country CareLink reports, not the default", async () => {
      stored.configuration = { countryCode: "gb" };
      await signInOver("");

      await page.getByRole("textbox").first().fill("https://new.example");
      await page.getByRole("button", { name: "Save" }).click();

      await expect.poll(() => calls.request?.countryCode).toBe("au");
    });

    it("still offers the save that completes a setup", async () => {
      await signInOver("", "save-and-finish");

      await page.getByRole("button", { name: "Save" }).click();

      await expect.poll(() => calls.activated).toBe(1);
    });

    it.each(["", "User-A1"])("says nothing when the field held %j", async (entered) => {
      await signInOver(entered);

      expect(page.getByTestId("carelink-name-replaced").elements()).toHaveLength(0);
    });
  });

  it("says that no profile came, and links a person who may change therapy to Profiles", async () => {
    capabilities.noProfileCame = true;
    grant.scopes = ["tenant.settings", "therapy.readwrite"];
    await render(ConnectorSetup, { props: { connectorId: "nightscout" } });

    const note = page.getByTestId("connector-no-profile");
    await expect.element(note).toMatchTextContent("No profile came from Nightscout");
    await expect
      .element(note.getByRole("link", { name: "Profiles" }))
      .toHaveAttribute("href", expect.stringMatching(/\/settings\/profile$/));
  });

  it("says only that no profile came to a person who may not change therapy", async () => {
    capabilities.noProfileCame = true;
    grant.scopes = ["tenant.settings", "therapy.read"];
    await render(ConnectorSetup, { props: { connectorId: "nightscout" } });

    const note = page.getByTestId("connector-no-profile");
    await expect.element(note).toBeVisible();
    expect(note.element().textContent?.trim()).toBe("No profile came from Nightscout");
    expect(note.getByRole("link").elements()).toHaveLength(0);
  });

  it("says nothing about profiles when the API does not", async () => {
    await render(ConnectorSetup, { props: { connectorId: "nightscout" } });

    await expect.element(page.getByRole("textbox").first()).toBeVisible();
    expect(page.getByTestId("connector-no-profile").elements()).toHaveLength(0);
  });

  it("says on the Tidepool page that glucose alerts need a sensor", async () => {
    await render(ConnectorSetup, { props: { connectorId: "tidepool" } });

    await expect
      .element(page.getByTestId("tidepool-finger-sticks"))
      .toMatchTextContent(/Glucose alerts and time in range use only sensor readings/);
  });

  it("says nothing about finger sticks on another page", async () => {
    await render(ConnectorSetup, { props: { connectorId: "nightscout" } });

    await expect.element(page.getByRole("textbox").first()).toBeVisible();
    expect(page.getByTestId("tidepool-finger-sticks").elements()).toHaveLength(0);
  });

  describe("the end of mylife Cloud", () => {
    const setup = (props: { connectorId: string; historyCardId?: string | null }) =>
      render(ConnectorSetup, { props: { primaryAction: "save-only", ...props } });

    it("is on the mylife page, with the link to the missing history and the way on", async () => {
      await setup({ connectorId: "mylife", historyCardId: "history" });

      const notice = page.getByTestId("mylife-ending");
      await expect.element(notice).toMatchTextContent(/December 31, 2026/);
      await expect.element(notice).toMatchTextContent(/use the Glooko connector/);
      await expect.element(notice).toMatchTextContent(/about 2 hours late/);
      await expect
        .element(notice)
        .toMatchTextContent(/in the reservoir, or the level of the pump battery/);
      await expect.element(notice).toMatchTextContent(/Include CGM backfill/);
      await expect
        .element(notice.getByRole("link", { name: "Fill in missing history" }))
        .toHaveAttribute("href", "#history");
    });

    it("says during setup where the history is after the person connects", async () => {
      await setup({ connectorId: "mylife" });

      const notice = page.getByTestId("mylife-ending");
      await expect.element(notice).toMatchTextContent(/After you connect, open mylife/);
      expect(notice.getByRole("link").elements()).toHaveLength(0);
      await expect.element(page.getByRole("textbox").first()).toBeVisible();
    });

    it("sends a reader who does not get the card to an owner", async () => {
      await setup({ connectorId: "mylife", historyCardId: null });

      const notice = page.getByTestId("mylife-ending");
      await expect.element(notice).toMatchTextContent(/Ask an owner of this site/);
      await expect.element(notice).not.toMatchTextContent(/After you connect/);
      expect(notice.getByRole("link").elements()).toHaveLength(0);
    });

    it("is on no other connector", async () => {
      await setup({ connectorId: "nightscout", historyCardId: "history" });

      await expect.element(page.getByRole("textbox").first()).toBeVisible();
      expect(page.getByTestId("mylife-ending").elements()).toHaveLength(0);
    });
  });
});
