import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, vi, beforeEach } from "vitest";
import { page as pageState } from "$app/state";
import { HistoryReachUnit, SyncDataType } from "@nocturne/api-client";
import { SyncRequestSchema } from "@nocturne/api-client/schemas";

// The dialog uses Tooltip.Root, whose provider the app layout supplies; the wrapper stands in for it.
import ConnectorDetailsDialog from "./connector-details-dialog-test-wrapper.svelte";

const onSync = vi.fn();

function renderDialog(
  props: {
    manualSyncRunning?: boolean;
    supportsHistoricalSync?: boolean;
    id?: string;
  } = {}
) {
  render(ConnectorDetailsDialog, {
    props: {
      open: true,
      onSync,
      manualSyncRunning: props.manualSyncRunning,
      selectedConnector: {
        id: props.id ?? "nightscout",
        name: "Nightscout",
        status: "Active",
        state: "Configured",
        isHealthy: true,
      },
      selectedConnectorCapabilities: {
        supportsManualSync: true,
        supportsHistoricalSync: props.supportsHistoricalSync ?? true,
      },
    },
  });
}

describe("ConnectorDetailsDialog", () => {
  beforeEach(() => {
    onSync.mockClear();
    pageState.data = { effectivePermissions: ["tenant.settings"] };
  });

  it("hides the manual sync controls from a viewer", async () => {
    pageState.data = { effectivePermissions: ["glucose.read"] };

    render(ConnectorDetailsDialog, {
      props: {
        open: true,
        selectedConnector: {
          id: "nightscout",
          name: "Nightscout",
          status: "Active",
          state: "Configured",
          isHealthy: true,
        },
        selectedConnectorCapabilities: {
          supportsManualSync: true,
          supportsHistoricalSync: true,
        },
      },
    });

    await expect.element(page.getByText("Nightscout")).toBeVisible();
    expect(
      page.getByRole("button", { name: "Sync a date range" }).elements()
    ).toHaveLength(0);
  });

  it("offers the manual sync controls to a member holding tenant.settings", async () => {
    render(ConnectorDetailsDialog, {
      props: {
        open: true,
        selectedConnector: {
          id: "nightscout",
          name: "Nightscout",
          status: "Active",
          state: "Configured",
          isHealthy: true,
        },
        selectedConnectorCapabilities: {
          supportsManualSync: true,
          supportsHistoricalSync: true,
        },
      },
    });

    await expect
      .element(page.getByRole("button", { name: "Sync a date range" }))
      .toBeVisible();
  });

  it("says a stalled connector brings no new readings, and still offers a sync", async () => {
    render(ConnectorDetailsDialog, {
      props: {
        open: true,
        selectedConnector: {
          id: "dexcom",
          name: "Dexcom",
          status: "Stalled",
          state: "Stalled",
          isHealthy: false,
          stateMessage: "Server text that the dialog does not show",
        },
        selectedConnectorCapabilities: {
          supportsManualSync: true,
          supportsHistoricalSync: true,
        },
      },
    });

    await expect.element(page.getByText("No new readings").first()).toBeVisible();
    await expect
      .element(page.getByText("The sync works, but the source sends no glucose readings.", { exact: false }))
      .toBeVisible();
    expect(page.getByText("Server text that the dialog does not show").elements()).toHaveLength(0);
    await expect
      .element(page.getByRole("button", { name: "Sync a date range" }))
      .toBeVisible();
  });

  it("offers the manual sync controls to a caretaker, who sets up data sources", async () => {
    pageState.data = { effectivePermissions: ["glucose.read", "treatments.readwrite", "connectors.readwrite"] };

    render(ConnectorDetailsDialog, {
      props: {
        open: true,
        selectedConnector: {
          id: "nightscout",
          name: "Nightscout",
          status: "Active",
          state: "Configured",
          isHealthy: true,
        },
        selectedConnectorCapabilities: {
          supportsManualSync: true,
          supportsHistoricalSync: true,
        },
      },
    });

    await expect
      .element(page.getByRole("button", { name: "Sync a date range" }))
      .toBeVisible();
  });

  it("offers the manual sync controls to an owner holding the wildcard scope", async () => {
    pageState.data = { effectivePermissions: ["*"] };

    render(ConnectorDetailsDialog, {
      props: {
        open: true,
        selectedConnector: {
          id: "nightscout",
          name: "Nightscout",
          status: "Active",
          state: "Configured",
          isHealthy: true,
        },
        selectedConnectorCapabilities: {
          supportsManualSync: true,
          supportsHistoricalSync: true,
        },
      },
    });

    await expect
      .element(page.getByRole("button", { name: "Sync a date range" }))
      .toBeVisible();
  });

  /** The command validates its payload against this schema before it syncs. */
  it("passes a range the command's schema accepts, and shows no result panel", async () => {
    renderDialog();

    await page.getByRole("button", { name: "Sync a date range" }).click();

    expect(onSync).toHaveBeenCalledTimes(1);
    const [connectorId, request] = onSync.mock.calls[0];
    expect(connectorId).toBe("nightscout");
    expect(SyncRequestSchema.safeParse(request).error?.issues ?? []).toEqual(
      []
    );
    expect(request).toMatchObject({
      from: expect.stringMatching(/^\d{4}-\d{2}-\d{2}T/),
      to: expect.stringMatching(/^\d{4}-\d{2}-\d{2}T/),
    });
    expect(request).not.toHaveProperty("dataTypes");
    expect(
      page.getByText("Sync initiated successfully").elements()
    ).toHaveLength(0);
  });

  it("passes the range the person chose", async () => {
    renderDialog();

    await page.getByLabelText("From").fill("2026-01-02T03:04");
    await page.getByLabelText("To").fill("2026-01-05T06:07");
    await page.getByRole("button", { name: "Sync a date range" }).click();

    expect(onSync).toHaveBeenCalledWith("nightscout", {
      from: new Date("2026-01-02T03:04").toISOString(),
      to: new Date("2026-01-05T06:07").toISOString(),
    });
  });

  it("passes an empty request for a connector with no historical sync", async () => {
    renderDialog({ supportsHistoricalSync: false });

    await page.getByRole("button", { name: "Sync recent data" }).click();

    expect(onSync).toHaveBeenCalledWith("nightscout", {});
  });

  it("passes the range and only food as the data type for a food download", async () => {
    renderDialog({ id: "myfitnesspal" });

    await page
      .getByRole("button", { name: "Download food definitions" })
      .click();

    expect(onSync).toHaveBeenCalledTimes(1);
    const [connectorId, request] = onSync.mock.calls[0];
    expect(connectorId).toBe("myfitnesspal");
    expect(SyncRequestSchema.safeParse(request).error?.issues ?? []).toEqual(
      []
    );
    expect(request.dataTypes).toEqual([SyncDataType.Food]);
    expect(request.from).toEqual(expect.stringMatching(/^\d{4}-\d{2}-\d{2}T/));
    expect(request.to).toEqual(expect.stringMatching(/^\d{4}-\d{2}-\d{2}T/));
    expect(page.getByText("Food sync completed").elements()).toHaveLength(0);
  });

  it("disables both sync buttons while a manual sync runs, and says why", async () => {
    renderDialog({ manualSyncRunning: true, id: "myfitnesspal" });

    await expect
      .element(page.getByRole("button", { name: "Sync a date range" }))
      .toBeDisabled();
    await expect
      .element(page.getByRole("button", { name: "Download food definitions" }))
      .toBeDisabled();
    await expect
      .element(page.getByText("Another sync is running. Wait for it to end."))
      .toBeVisible();
  });

  it("enables the sync buttons and gives no reason when no manual sync runs", async () => {
    renderDialog({ id: "myfitnesspal" });

    await expect
      .element(page.getByRole("button", { name: "Sync a date range" }))
      .toBeEnabled();
    await expect
      .element(page.getByRole("button", { name: "Download food definitions" }))
      .toBeEnabled();
    expect(
      page.getByText("Another sync is running. Wait for it to end.").elements()
    ).toHaveLength(0);
  });

  describe("history reach", () => {
    function renderWithReach(
      supportsHistoricalSync: boolean,
      historyReach: { unit: HistoryReachUnit; amount: number }
    ) {
      render(ConnectorDetailsDialog, {
        props: {
          open: true,
          selectedConnector: {
            id: "dexcom",
            name: "Dexcom",
            status: "Active",
            state: "Configured",
            isHealthy: true,
          },
          selectedConnectorCapabilities: {
            supportsManualSync: true,
            supportsHistoricalSync,
            historyReach,
          },
        },
      });
    }

    it("states no reach for a connector without historical sync", async () => {
      renderWithReach(false, { unit: HistoryReachUnit.Hours, amount: 12 });

      await expect
        .element(page.getByText("Historical sync is not supported for this connector."))
        .toBeVisible();
      expect(page.getByText("A date range with no start date").elements()).toHaveLength(0);
    });

    it("words the reach of a connector with historical sync", async () => {
      renderWithReach(true, { unit: HistoryReachUnit.Months, amount: 6 });

      await expect
        .element(page.getByText("A date range with no start date gets the last 6 months of data."))
        .toBeVisible();
    });

    it("uses the singular for one unit", async () => {
      renderWithReach(true, { unit: HistoryReachUnit.Days, amount: 1 });

      await expect
        .element(page.getByText("A date range with no start date gets the last 1 day of data."))
        .toBeVisible();
    });

    it("words the reach of a connector that serves its whole history", async () => {
      renderWithReach(true, { unit: HistoryReachUnit.Whole, amount: 0 });

      await expect
        .element(page.getByText("A date range with no start date gets all of the history."))
        .toBeVisible();
    });
  });
});
