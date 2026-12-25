import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, it, expect, vi } from "vitest";
import {
  ConnectionStatus,
  ConnectorRead,
  ConnectorSourceEnd,
  ConnectorSyncReason,
} from "@nocturne/api-client";

let tenantsImpl: () => Promise<unknown>;
let connectorsResult: unknown = null;
let jobErrorCode = "connector_reset_failed";

vi.mock("#lib/api/generated/tenants.generated.remote.js", () => ({
  getAll: () => createQueryResource(() => tenantsImpl()),
}));

vi.mock("#lib/api/generated/connectorAdmins.generated.remote.js", () => ({
  getTenantConnectors: () => createQueryResource(() => Promise.resolve(connectorsResult)),
  resetTenantCursors: () => Promise.resolve({ jobId: "reset-job" }),
  getResetJobStatus: () =>
    createQueryResource(() =>
      Promise.resolve({
        state: "Failed",
        errorMessage: jobErrorCode,
        connectors: [],
        completedConnectors: 1,
        totalConnectors: 1,
      })
    ),
  cancelResetJob: () => Promise.resolve(),
}));

import ConnectorCursorsPage from "./+page.svelte";
import { createQueryResource } from "#lib/test-stubs/remote-resource.js";

function rejection(status: number, message: string) {
  return Promise.reject({ status, body: { message } });
}

describe("settings/admin/connector-cursors", () => {
  beforeEach(() => {
    connectorsResult = null;
    jobErrorCode = "connector_reset_failed";
  });

  async function startReset() {
    tenantsImpl = () =>
      Promise.resolve([{ id: "tenant", displayName: "Example", slug: "example" }]);
    connectorsResult = {
      connectors: [{ connectorName: "GoogleHealth", status: ConnectionStatus.Active }],
    };
    await render(ConnectorCursorsPage, {});

    await page.getByText("Select a tenant", { exact: true }).click();
    await page.getByRole("option", { name: "Example (example)" }).click();
    await page.getByRole("button", { name: "Reset cursors", exact: true }).click();
    await page
      .getByRole("alertdialog")
      .getByRole("button", { name: "Reset cursors", exact: true })
      .click();
  }

  it.each([
    ["connector_reset_job_failed", "The reset did not run. Try again."],
    ["connector_reset_tenant_missing", "The tenant no longer exists."],
  ])("renders copy for the job failure code %s", async (code, copy) => {
    jobErrorCode = code;
    await startReset();

    await expect.element(page.getByText(copy)).toBeVisible();
    await expect.element(page.getByText(code, { exact: true })).not.toBeInTheDocument();
  });

  it("renders localized copy for the connector reset failure code", async () => {
    tenantsImpl = () =>
      Promise.resolve([{ id: "tenant", displayName: "Example", slug: "example" }]);
    connectorsResult = {
      connectors: [{ connectorName: "GoogleHealth", status: ConnectionStatus.Active }],
    };
    await render(ConnectorCursorsPage, {});

    await page.getByText("Select a tenant", { exact: true }).click();
    await page.getByRole("option", { name: "Example (example)" }).click();
    await page.getByRole("button", { name: "Reset cursors", exact: true }).click();
    await page
      .getByRole("alertdialog")
      .getByRole("button", { name: "Reset cursors", exact: true })
      .click();

    await expect
      .element(
        page.getByText(
          "One or more connectors failed. Review the connector details and retry the failed range."
        )
      )
      .toBeVisible();
    await expect
      .element(page.getByText("connector_reset_failed", { exact: true }))
      .not.toBeInTheDocument();
  });

  it("labels each connector as its tenant sees it", async () => {
    tenantsImpl = () =>
      Promise.resolve([{ id: "tenant", displayName: "Example", slug: "example" }]);
    connectorsResult = {
      connectors: [
        { connectorName: "glooko", status: ConnectionStatus.Quiet },
        { connectorName: "dexcom", status: ConnectionStatus.Stopped },
      ],
    };
    await render(ConnectorCursorsPage, {});

    await page.getByText("Select a tenant", { exact: true }).click();
    await page.getByRole("option", { name: "Example (example)" }).click();

    await expect.element(page.getByText("Quiet", { exact: true })).toBeVisible();
    await expect.element(page.getByText("Stopped", { exact: true })).toBeVisible();
    expect(page.getByText("Healthy").elements()).toHaveLength(0);
  });

  it("names the read that failed after a connector's error", async () => {
    tenantsImpl = () =>
      Promise.resolve([{ id: "tenant", displayName: "Example", slug: "example" }]);
    connectorsResult = {
      connectors: [
        {
          connectorName: "gluroo",
          status: ConnectionStatus.Error,
          lastErrorReason: ConnectorSyncReason.FetchFailed,
          lastErrorRead: { read: ConnectorRead.Profiles, status: 400 },
        },
      ],
    };
    await render(ConnectorCursorsPage, {});

    await page.getByText("Select a tenant", { exact: true }).click();
    await page.getByRole("option", { name: "Example (example)" }).click();

    await expect.element(page.getByText("(Profiles, 400)")).toBeVisible();
  });

  it("says that the source ended beside why the last sync failed", async () => {
    tenantsImpl = () =>
      Promise.resolve([{ id: "tenant", displayName: "Example", slug: "example" }]);
    connectorsResult = {
      connectors: [
        {
          connectorName: "mylife",
          status: ConnectionStatus.Error,
          lastErrorReason: ConnectorSyncReason.SourceUnreachable,
          sourceEnd: ConnectorSourceEnd.MyLifeCloud,
        },
      ],
    };
    await render(ConnectorCursorsPage, {});

    await page.getByText("Select a tenant", { exact: true }).click();
    await page.getByRole("option", { name: "Example (example)" }).click();

    await expect
      .element(page.getByText(/The service did not answer.*mylife Cloud ends/))
      .toBeVisible();
  });

  it("shows the server's reason when the tenant list cannot load", async () => {
    tenantsImpl = () => rejection(503, "Tenant directory is locked while a restore runs.");

    await render(ConnectorCursorsPage, {});

    await expect
      .element(page.getByText("Tenant directory is locked while a restore runs."))
      .toBeVisible();
  });

  it("keeps its own sentence when the client wrote the reason", async () => {
    tenantsImpl = () => rejection(500, "Failed to execute remote function");

    await render(ConnectorCursorsPage, {});

    await expect.element(page.getByText("Failed to load tenants.")).toBeVisible();
  });
});
