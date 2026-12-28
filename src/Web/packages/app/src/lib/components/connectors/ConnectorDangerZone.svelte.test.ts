import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, beforeEach, vi } from "vitest";
import { page as pageState } from "$app/state";

let deleteConfigImpl: () => Promise<unknown>;
let deleteDataImpl: () => Promise<unknown>;
let deleteDataArgs: unknown[] = [];

vi.mock("#lib/api/generated/configurations.generated.remote.js", () => ({
  deleteConfiguration: () => deleteConfigImpl(),
}));

vi.mock("#lib/api/generated/services.generated.remote.js", () => ({
  deleteConnectorData: (args: unknown) => {
    deleteDataArgs.push(args);
    return deleteDataImpl();
  },
}));

import ConnectorDangerZone from "./ConnectorDangerZone.svelte";

// A rejected generated remote function is SvelteKit's `HttpError`: a plain
// `{ status, body }` with no `Error` in its prototype chain.
function rejection(status: number, message: string) {
  return Promise.reject({ status, body: { message } });
}

async function attemptDeleteConfiguration() {
  await render(ConnectorDangerZone, {
    props: {
      connectorId: "dexcom",
      displayName: "Dexcom",
      hasExistingConfig: true,
      hasData: false,
      dataSummary: null,
    },
  });

  await page.getByRole("button", { name: "Delete config", exact: true }).click();
  await page.getByRole("button", { name: "Delete configuration", exact: true }).click();
}

async function attemptDeleteData() {
  await render(ConnectorDangerZone, {
    props: {
      connectorId: "dexcom",
      displayName: "Dexcom",
      hasExistingConfig: false,
      hasData: true,
      dataSummary: null,
    },
  });

  await page.getByRole("button", { name: "Delete data", exact: true }).click();
  await page.getByRole("textbox").fill("DELETE");
  await page.getByRole("button", { name: "Delete all data" }).click();
}

describe("ConnectorDangerZone", () => {
  beforeEach(() => {
    deleteConfigImpl = () => Promise.resolve({});
    deleteDataImpl = () => Promise.resolve({ success: true, totalDeleted: 1 });
    deleteDataArgs = [];
    pageState.data = { effectivePermissions: ["tenant.settings"] };
  });

  it("is where the link of the connector form goes", async () => {
    await render(ConnectorDangerZone, {
      props: {
        connectorId: "librelinkup",
        displayName: "LibreLinkUp",
        hasExistingConfig: true,
        hasData: true,
        dataSummary: null,
      },
    });

    const target = document.getElementById("connector-danger-zone");
    expect(target?.textContent).toContain("Delete synced data");
  });

  it("deletes synced data without allowing re-import by default", async () => {
    await attemptDeleteData();

    await expect.poll(() => deleteDataArgs).toEqual([{ id: "dexcom", allowReimport: false }]);
  });

  it("keeps the data delete off until the word is typed, and asks for none to delete a configuration", async () => {
    await render(ConnectorDangerZone, {
      props: {
        connectorId: "dexcom",
        displayName: "Dexcom",
        hasExistingConfig: true,
        hasData: true,
        dataSummary: null,
      },
    });

    await page.getByRole("button", { name: "Delete data", exact: true }).click();
    await expect.element(page.getByRole("button", { name: "Delete all data" })).toBeDisabled();
    await page.getByRole("button", { name: "Cancel" }).click();

    await page.getByRole("button", { name: "Delete config", exact: true }).click();
    await expect
      .element(page.getByRole("button", { name: "Delete configuration", exact: true }))
      .toBeEnabled();
    expect(page.getByRole("textbox").elements()).toHaveLength(0);
  });

  it("closes and tells its owner once the configuration is deleted", async () => {
    const onConfigDeleted = vi.fn();
    await render(ConnectorDangerZone, {
      props: {
        connectorId: "dexcom",
        displayName: "Dexcom",
        hasExistingConfig: true,
        hasData: false,
        dataSummary: null,
        onConfigDeleted,
      },
    });

    await page.getByRole("button", { name: "Delete config", exact: true }).click();
    expect(onConfigDeleted).not.toHaveBeenCalled();
    await page.getByRole("button", { name: "Delete configuration", exact: true }).click();

    await expect.poll(() => onConfigDeleted.mock.calls.length).toBe(1);
    await expect.element(page.getByRole("alertdialog")).not.toBeInTheDocument();
  });

  it("allows re-import of synced data when the option is checked", async () => {
    await render(ConnectorDangerZone, {
      props: {
        connectorId: "dexcom",
        displayName: "Dexcom",
        hasExistingConfig: false,
        hasData: true,
        dataSummary: null,
      },
    });

    await page.getByRole("button", { name: "Delete data", exact: true }).click();
    await page.getByRole("checkbox", { name: /Allow re-import/ }).click();
    await page.getByRole("textbox").fill("DELETE");
    await page.getByRole("button", { name: "Delete and allow re-import" }).click();

    await expect.poll(() => deleteDataArgs).toEqual([{ id: "dexcom", allowReimport: true }]);
  });

  it("says what the delete does to the connector, and what it removes", async () => {
    await render(ConnectorDangerZone, {
      props: {
        connectorId: "dexcom",
        displayName: "Dexcom",
        hasExistingConfig: true,
        hasData: true,
        dataSummary: { recordCounts: { Glucose: 4100 }, total: 4100 },
      },
    });

    await page.getByRole("button", { name: "Delete data", exact: true }).click();
    const confirm = page.getByRole("alertdialog");
    await expect
      .element(confirm)
      .toMatchTextContent("all the records that this connector imported from Dexcom");
    await expect.element(confirm).toMatchTextContent("4,100");
    await expect.element(confirm).toMatchTextContent("The connector is disabled");
    await page.getByRole("checkbox", { name: /Allow re-import/ }).click();
    await expect.element(confirm).toMatchTextContent("The connector stays enabled");
  });

  it("hides every destructive control from a viewer", async () => {
    pageState.data = { effectivePermissions: ["glucose.read"] };

    await render(ConnectorDangerZone, {
      props: {
        connectorId: "dexcom",
        displayName: "Dexcom",
        hasExistingConfig: true,
        hasData: true,
        dataSummary: null,
      },
    });

    expect(
      page.getByRole("button", { name: "Delete config", exact: true }).elements()
    ).toHaveLength(0);
    expect(page.getByRole("button", { name: "Delete data", exact: true }).elements()).toHaveLength(
      0
    );
  });

  it("offers a caretaker the configuration delete and says why the data delete is not theirs", async () => {
    pageState.data = {
      effectivePermissions: ["glucose.read", "treatments.readwrite", "connectors.readwrite"],
    };

    await render(ConnectorDangerZone, {
      props: {
        connectorId: "dexcom",
        displayName: "Dexcom",
        hasExistingConfig: true,
        hasData: true,
        dataSummary: null,
      },
    });

    await expect
      .element(page.getByRole("button", { name: "Delete config", exact: true }))
      .toBeEnabled();
    await expect
      .element(page.getByRole("button", { name: "Delete data", exact: true }))
      .toBeDisabled();
    await expect
      .element(page.getByTestId("connector-delete-data-reason"))
      .toMatchTextContent(
        "Only members who can manage this site's settings can delete synced data."
      );
  });

  it("gives a settings holder the data delete with no reason", async () => {
    await render(ConnectorDangerZone, {
      props: {
        connectorId: "dexcom",
        displayName: "Dexcom",
        hasExistingConfig: true,
        hasData: true,
        dataSummary: null,
      },
    });

    await expect
      .element(page.getByRole("button", { name: "Delete data", exact: true }))
      .toBeEnabled();
    expect(page.getByTestId("connector-delete-data-reason").elements()).toHaveLength(0);
  });

  it("hides every destructive control from the demo visitor", async () => {
    pageState.data = {
      effectivePermissions: ["tenant.settings"],
      refusedAsDemoSubject: true,
    };

    await render(ConnectorDangerZone, {
      props: {
        connectorId: "dexcom",
        displayName: "Dexcom",
        hasExistingConfig: true,
        hasData: true,
        dataSummary: null,
      },
    });

    expect(
      page.getByRole("button", { name: "Delete config", exact: true }).elements()
    ).toHaveLength(0);
    expect(page.getByRole("button", { name: "Delete data", exact: true }).elements()).toHaveLength(
      0
    );
  });

  it("offers the controls to a member holding tenant.settings", async () => {
    await render(ConnectorDangerZone, {
      props: {
        connectorId: "dexcom",
        displayName: "Dexcom",
        hasExistingConfig: true,
        hasData: true,
        dataSummary: null,
      },
    });

    await expect
      .element(page.getByRole("button", { name: "Delete config", exact: true }))
      .toBeVisible();
    await expect
      .element(page.getByRole("button", { name: "Delete data", exact: true }))
      .toBeVisible();
  });

  it("offers the controls to an owner holding the wildcard scope", async () => {
    pageState.data = { effectivePermissions: ["*"] };

    await render(ConnectorDangerZone, {
      props: {
        connectorId: "dexcom",
        displayName: "Dexcom",
        hasExistingConfig: true,
        hasData: true,
        dataSummary: null,
      },
    });

    await expect
      .element(page.getByRole("button", { name: "Delete config", exact: true }))
      .toBeVisible();
  });

  it("shows the server's reason when deleting the configuration is refused", async () => {
    deleteConfigImpl = () =>
      rejection(409, "Stop the running sync before deleting this connector.");

    await attemptDeleteConfiguration();

    await expect
      .element(page.getByText("Stop the running sync before deleting this connector."))
      .toBeInTheDocument();
  });

  it("keeps a server fault behind the component's own wording", async () => {
    deleteConfigImpl = () => rejection(500, "npgsql: connection reset");

    await attemptDeleteConfiguration();

    await expect
      .element(page.getByText("Failed to delete configuration").first())
      .toBeInTheDocument();
    await expect.element(page.getByText("npgsql: connection reset")).not.toBeInTheDocument();
  });

  it("shows the server's reason when deleting synced data is refused", async () => {
    deleteDataImpl = () => rejection(409, "A deduplication job is still running on this data.");

    await attemptDeleteData();

    await expect
      .element(page.getByText("A deduplication job is still running on this data."))
      .toBeInTheDocument();
  });

  it("says an import, not a sync, holds the data of an import connector", async () => {
    deleteDataImpl = () =>
      Promise.reject({
        status: 409,
        body: { message: "An import is running for this connector.", code: "import_running" },
      });

    await attemptDeleteData();

    await expect
      .element(page.getByText(/An import or a delete is in progress for this connector/))
      .toBeInTheDocument();
  });
});
