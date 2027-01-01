import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import {
  GlookoModeChangeOutcome,
  GlookoReadMode,
  SyncDataType,
  type GlookoModeStatus,
} from "@nocturne/api-client";

const server = vi.hoisted(() => ({
  log: [] as string[],
  active: true,
  scopes: ["tenant.settings", "connectors.readwrite"] as string[],
  outcome: "changed" as string,
  /** What happens on the server when a confirmation arrives, before it answers. */
  onConfirm: () => {},
  settings: {} as Record<string, unknown>,
  stored: {} as Record<string, unknown>,
  /** What the server says about settings that are not saved yet. */
  wanted: {} as Record<string, unknown>,
  described: {} as Record<string, unknown>,
}));

vi.mock("#lib/api/generated/glookoModes.generated.remote.js", async () => {
  const { remoteCommand, remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getGlookoMode: () => remoteQuery(() => server.stored),
    describeGlookoMode: (settings: Record<string, unknown>) =>
      remoteQuery(() => {
        server.described = settings;
        return server.wanted;
      }),
    confirmGlookoMode: remoteCommand((arg) => {
      const { mode, types } = arg as { mode: string; types: string[] };
      server.log.push(["confirm", mode, ...types].join(" "));
      server.onConfirm();
      return Promise.resolve({ outcome: server.outcome });
    }),
  };
});

vi.mock("#lib/api/generated/myPermissions.generated.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return { getMyPermissions: () => remoteQuery(() => ({ scopes: server.scopes })) };
});

vi.mock("#lib/api/generated/configurations.generated.remote.js", async () => {
  const { remoteCommand, remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getAllConnectorStatus: () => remoteQuery(() => []),
    getSchema: () =>
      remoteQuery(() => ({
        type: "object",
        properties: {
          useSsv2Sync: { type: "boolean", title: "Granular", default: false },
        },
      })),
    getConfiguration: () =>
      remoteQuery(() => ({ configuration: server.settings, isActive: server.active })),
    getEffectiveConfiguration: () => remoteQuery(() => ({})),
    saveConfiguration: remoteCommand(() => {
      server.log.push("save");
      return Promise.resolve({});
    }),
    saveSecrets: remoteCommand(() => Promise.resolve({})),
    setActive: remoteCommand(() => Promise.resolve({})),
    deleteConfiguration: remoteCommand(() => Promise.resolve({})),
  };
});

vi.mock("#lib/api/generated/services.generated.remote.js", async () => {
  const { remoteCommand, remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getServicesOverview: () =>
      remoteQuery(() => ({ availableConnectors: [{ id: "glooko", name: "Glooko" }] })),
    getConnectorCapabilities: () => remoteQuery(() => ({})),
    getConnectorDataSummary: () => remoteQuery(() => ({ total: 0 })),
    deleteConnectorData: remoteCommand(() => Promise.resolve({})),
    triggerConnectorSync: remoteCommand(() => {
      server.log.push("sync");
      return Promise.resolve({});
    }),
  };
});

import ConnectorSetup from "./ConnectorSetup.svelte";

const inV3: GlookoModeStatus = {
  asked: GlookoReadMode.V3,
  inUse: GlookoReadMode.V3,
  needsConfirmation: false,
  turnedOn: [],
  onlyTurnedOn: false,
  deleteStopped: false,
  importing: false,
  editedRecords: 0,
  deletedRecords: 0,
  storedTwice: false,
  repairsStoredTwice: false,
};
const toGranular: GlookoModeStatus = {
  ...inV3,
  asked: GlookoReadMode.Ssv2,
  needsConfirmation: true,
};

const open = () =>
  render(ConnectorSetup, { props: { connectorId: "glooko", primaryAction: "save-only" } });
const question = page.getByTestId("glooko-mode-question");
const dialog = page.getByRole("alertdialog");
const agree = () => dialog.getByRole("button", { name: "Delete and import again" }).click();

async function saveGranular() {
  await open();
  await page.getByText(/^Advanced/).click();
  await page.getByRole("switch").last().click();
  await page.getByRole("button", { name: "Save" }).click();
}

describe("the sync mode of Glooko", () => {
  beforeEach(() => {
    server.log = [];
    server.active = true;
    server.scopes = ["tenant.settings", "connectors.readwrite"];
    server.outcome = GlookoModeChangeOutcome.Changed;
    server.onConfirm = () => {};
    server.settings = { useSsv2Sync: false };
    server.stored = { ...inV3 };
    server.wanted = { ...toGranular, editedRecords: 1, deletedRecords: 2 };
  });

  it("asks before it saves another mode, then deletes and starts the import", async () => {
    await saveGranular();

    await expect.element(dialog).toMatchTextContent(/Change the sync mode to Granular Sync\?/);
    await expect.element(dialog).toMatchTextContent(/records of all dates/);
    await expect
      .element(question)
      .toMatchTextContent(/insulin on board and carbs on board are too low/);
    await expect.element(question).toMatchTextContent(/At least 1 changed record\b/);
    await expect.element(question).toMatchTextContent(/At least 2 deleted records/);
    await expect.element(page.getByTestId("glooko-mode-food")).not.toBeInTheDocument();
    expect(server.log).toEqual([]);

    await agree();

    await expect.poll(() => server.log).toEqual(["save", "confirm ssv2", "sync"]);
  });

  it("says which food is lost before the person agrees", async () => {
    server.wanted = { ...toGranular, mealsWithFood: 3 };
    await saveGranular();

    await expect
      .element(page.getByTestId("glooko-mode-food"))
      .toMatchTextContent(
        /3 meals .* have food .* same time and the same carbs\. If not, the meal loses its food\./
      );
    expect(server.log).toEqual([]);
  });

  it("saves nothing when the person cancels", async () => {
    await saveGranular();
    await dialog.getByRole("button", { name: "Cancel" }).click();

    await expect.element(page.getByText(/did not save the connector/)).toBeVisible();
    expect(server.log).toEqual([]);
  });

  it("names the date from which records are deleted when older ones stay", async () => {
    server.stored = { ...inV3, asked: GlookoReadMode.V2, needsConfirmation: true };
    server.stored.deletesFrom = "2026-06-28T12:00:00Z";
    await open();
    await page.getByTestId("glooko-mode-review").click();

    await expect
      .element(dialog)
      .toMatchTextContent(/from .*2026.* until now.*Older records stay\./);
    await expect.element(page.getByTestId("glooko-mode-counts")).not.toBeInTheDocument();
  });

  it("saves without a question when no records are stored", async () => {
    server.wanted = { ...toGranular, needsConfirmation: false };
    await saveGranular();

    await expect.poll(() => server.log).toEqual(["save"]);
  });

  it.each([
    ["the connector is off", () => (server.active = false), /enable the connector first/],
    [
      "the person cannot delete records",
      () => (server.scopes = ["connectors.readwrite"]),
      /Only members who can manage/,
    ],
  ])("offers no confirmation when %s", async (_, arrange, reason) => {
    arrange();
    server.stored = { ...toGranular };
    await open();

    await expect.element(page.getByTestId("glooko-mode-waiting")).toMatchTextContent(reason);
    await expect.element(page.getByTestId("glooko-mode-review")).not.toBeInTheDocument();
  });

  it("shows a change that waits, and the mode in use until then", async () => {
    server.stored = { ...toGranular };
    await open();

    await expect
      .element(page.getByTestId("glooko-mode-waiting"))
      .toMatchTextContent(/Selected sync mode: Granular Sync\. Sync mode in use: V3 API\./);
    await page.getByTestId("glooko-mode-review").click();
    await agree();

    await expect.poll(() => server.log).toEqual(["confirm ssv2", "sync"]);
  });

  it.each([
    [GlookoModeChangeOutcome.SignInFailed, /sign-in to Glooko failed, so Nocturne deleted nothing/],
    [GlookoModeChangeOutcome.ConnectorOff, /connector is off, so Nocturne deleted nothing/],
    [GlookoModeChangeOutcome.SyncRunning, /in progress, so Nocturne deleted nothing/],
    [GlookoModeChangeOutcome.NotWaiting, /settings changed .* deleted nothing/],
    [GlookoModeChangeOutcome.DeleteFailed, /delete stopped before it was complete/],
  ])("starts no import after %s and says why", async (outcome, reason) => {
    server.outcome = outcome;
    server.stored = { ...toGranular };
    await open();
    await page.getByTestId("glooko-mode-review").click();
    await agree();

    await expect.element(page.getByTestId("glooko-mode-failure")).toMatchTextContent(reason);
    expect(server.log).toEqual(["confirm ssv2"]);
  });

  it("asks again when the settings now delete other types", async () => {
    server.settings = { useSsv2Sync: false, email: "user@example.com" };
    server.wanted = { ...toGranular, deletesTypes: [SyncDataType.Boluses] };
    server.onConfirm = () => {
      server.outcome = GlookoModeChangeOutcome.NotWaiting;
      server.stored = {
        ...toGranular,
        deletesTypes: [SyncDataType.ManualBG, SyncDataType.Boluses],
      };
      server.onConfirm = () => (server.outcome = GlookoModeChangeOutcome.Changed);
    };
    await saveGranular();
    await expect.element(question).toMatchTextContent(/imports them again: Boluses\./);
    expect(server.described).toEqual({ useSsv2Sync: true });
    await agree();

    await expect
      .element(question)
      .toMatchTextContent(/settings changed .*: Manual BG and Boluses\./);
    expect(server.log).toEqual(["save", "confirm ssv2 Boluses"]);
    await agree();
    await expect
      .poll(() => server.log)
      .toEqual(["save", "confirm ssv2 Boluses", "confirm ssv2 ManualBG Boluses", "sync"]);
  });

  it("says that the settings are saved when the person cancels the second question", async () => {
    server.outcome = GlookoModeChangeOutcome.NotWaiting;
    server.wanted = { ...toGranular, deletesTypes: [SyncDataType.Boluses] };
    server.stored = { ...inV3 };
    server.onConfirm = () =>
      (server.stored = { ...toGranular, deletesTypes: [SyncDataType.ManualBG] });
    await saveGranular();
    await agree();
    await expect.element(question).toMatchTextContent(/settings changed/);
    await dialog.getByRole("button", { name: "Cancel" }).click();

    await expect
      .element(page.getByTestId("glooko-mode-failure"))
      .toMatchTextContent(/settings are saved, and Nocturne deleted nothing/);
    expect(server.log).toEqual(["save", "confirm ssv2 Boluses"]);
  });

  it("warns until the import is complete", async () => {
    server.stored = { ...inV3, importing: true };
    await open();

    await expect
      .element(page.getByTestId("glooko-mode-importing"))
      .toMatchTextContent(/WARNING: .* can be too low\. .*first full sync/);
  });

  it("warns about a delete that stopped until the change is complete", async () => {
    server.stored = { ...inV3, needsConfirmation: true, deleteStopped: true };
    await open();

    await expect
      .element(page.getByTestId("glooko-mode-stopped"))
      .toMatchTextContent(/WARNING: .* can be too low/);
    await page.getByTestId("glooko-mode-review").click();
    await agree();
    await expect.poll(() => server.log).toEqual(["confirm v3", "sync"]);
  });

  it("warns about a delete that stopped also while its types are off", async () => {
    server.stored = { ...inV3, deleteStopped: true };
    await open();

    const notice = page.getByTestId("glooko-mode-stopped");
    await expect.element(notice).toMatchTextContent(/WARNING: .* turn them on again/);
    await expect.element(page.getByTestId("glooko-mode-review")).not.toBeInTheDocument();
  });

  it("keeps the setup open when the change was not made", async () => {
    server.outcome = GlookoModeChangeOutcome.SignInFailed;
    const onComplete = vi.fn();
    await render(ConnectorSetup, {
      props: { connectorId: "glooko", primaryAction: "save-and-finish", onComplete },
    });
    await page.getByText(/^Advanced/).click();
    await page.getByRole("switch").last().click();
    await page.getByRole("button", { name: "Save" }).click();
    await agree();

    await expect.element(page.getByTestId("glooko-mode-failure")).toBeVisible();
    expect(onComplete).not.toHaveBeenCalled();
  });

  it("asks about a type that is turned on after the change", async () => {
    server.stored = {
      ...inV3,
      needsConfirmation: true,
      turnedOn: [SyncDataType.Glucose],
      onlyTurnedOn: true,
      deletesTypes: [SyncDataType.Glucose],
    };
    await open();
    await expect.element(page.getByTestId("glooko-mode-types")).toMatchTextContent(/: Glucose\./);
    await page.getByTestId("glooko-mode-review").click();

    await expect.element(question).toMatchTextContent(/only for these types: Glucose\./);
    await agree();
    await expect.poll(() => server.log).toEqual(["confirm v3 Glucose", "sync"]);
  });

  it("offers to repair records that are stored twice", async () => {
    server.stored = { ...inV3, storedTwice: true, repairsStoredTwice: true };
    await open();

    await expect.element(page.getByTestId("glooko-mode-twice")).toMatchTextContent(/count twice/);
    await page.getByTestId("glooko-mode-review").click();
    await agree();
    await expect.poll(() => server.log).toEqual(["confirm v3", "sync"]);
  });

  it("names the full delete when the doubled days are older than the mode imports", async () => {
    server.stored = { ...inV3, storedTwice: true, twiceBeforeImport: true };
    await open();

    await expect
      .element(page.getByTestId("glooko-mode-twice"))
      .toMatchTextContent(/"Delete data" .* "Allow re-import"/);
    await expect.element(page.getByTestId("glooko-mode-review")).not.toBeInTheDocument();
  });

  it("says which doubled types stay and offers no repair that leaves them", async () => {
    server.stored = { ...inV3, storedTwice: true, notImportedTwice: [SyncDataType.ManualBG] };
    await open();

    const notice = page.getByTestId("glooko-mode-twice");
    await expect.element(notice).toMatchTextContent(/All these records stay .*: Manual BG\./);
    await expect.element(notice).not.toMatchTextContent(/Delete data/);
    await expect.element(page.getByTestId("glooko-mode-review")).not.toBeInTheDocument();
  });

  it("says which doubled types a waiting change leaves", async () => {
    server.stored = {
      ...toGranular,
      storedTwice: true,
      notImportedTwice: [SyncDataType.ManualBG],
      twiceBeforeImport: true,
    };
    await open();

    const notice = page.getByTestId("glooko-mode-twice");
    await expect.element(notice).toMatchTextContent(/After the change above, .*: Manual BG\./);
    await expect.element(notice).toMatchTextContent(/too old to import again/);
    await expect.element(notice).not.toMatchTextContent(/The change above repairs them/);
    await expect.element(page.getByTestId("glooko-mode-review")).toBeVisible();
  });

  it("says which doubled types the import of turned-on types repairs", async () => {
    server.stored = {
      ...inV3,
      needsConfirmation: true,
      turnedOn: [SyncDataType.ManualBG, SyncDataType.DeviceEvents],
      onlyTurnedOn: true,
      storedTwice: true,
      notImportedTwice: [SyncDataType.Glucose],
      repairedTwice: [SyncDataType.ManualBG],
    };
    await open();

    const notice = page.getByTestId("glooko-mode-twice");
    await expect
      .element(notice)
      .toMatchTextContent(/The import above repairs only these types: Manual BG\. .*: Glucose\./);
    await expect.element(notice).not.toMatchTextContent(/All these records stay/);
  });

  it("says nothing about an account that is read in one mode", async () => {
    await open();

    await expect.element(page.getByTestId("connector-enable")).toBeVisible();
    for (const notice of ["waiting", "types", "twice"])
      await expect.element(page.getByTestId(`glooko-mode-${notice}`)).not.toBeInTheDocument();
  });
});
