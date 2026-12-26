import { ConnectorRead, ConnectorSourceEnd, ConnectorSyncReason } from "#lib/api/index.js";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, vi, beforeEach } from "vitest";
import { page as pageState } from "$app/state";
import {
  ConnectionStatus,
  ConnectorWriteBackPause,
  HistoryReachUnit,
  SyncDataType,
} from "@nocturne/api-client";
import { SyncRequestSchema } from "@nocturne/api-client/schemas";

import WithTooltipProvider from "#lib/test-stubs/WithTooltipProvider.test-stub.svelte";
import ConnectorDetailsDialog from "./ConnectorDetailsDialog.svelte";

// The dialog uses Tooltip.Root, whose provider the app layout supplies.
async function renderIn(options: { props: Record<string, unknown> }) {
  return render(WithTooltipProvider, {
    props: { component: ConnectorDetailsDialog, componentProps: options.props },
  });
}

const onSync = vi.fn();

async function renderDialog(
  props: {
    manualSyncRunning?: boolean;
    syncing?: boolean;
    supportsHistoricalSync?: boolean;
    id?: string;
  } = {}
) {
  await renderIn({
    props: {
      open: true,
      onSync,
      manualSyncRunning: props.manualSyncRunning,
      syncing: props.syncing,
      selectedConnector: {
        id: props.id ?? "nightscout",
        name: "Nightscout",
        status: ConnectionStatus.Active,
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

    await renderIn({
      props: {
        open: true,
        selectedConnector: {
          id: "nightscout",
          name: "Nightscout",
          status: ConnectionStatus.Active,
        },
        selectedConnectorCapabilities: {
          supportsManualSync: true,
          supportsHistoricalSync: true,
        },
      },
    });

    await expect.element(page.getByText("Nightscout")).toBeVisible();
    expect(page.getByRole("button", { name: "Sync a date range" }).elements()).toHaveLength(0);
  });

  it("offers the manual sync controls to a member holding tenant.settings", async () => {
    await renderIn({
      props: {
        open: true,
        selectedConnector: {
          id: "nightscout",
          name: "Nightscout",
          status: ConnectionStatus.Active,
        },
        selectedConnectorCapabilities: {
          supportsManualSync: true,
          supportsHistoricalSync: true,
        },
      },
    });

    await expect.element(page.getByRole("button", { name: "Sync a date range" })).toBeVisible();
  });

  it.each([
    [ConnectionStatus.Active, "Active", true],
    [ConnectionStatus.Quiet, "Quiet", true],
    [ConnectionStatus.Stopped, "Stopped", true],
    [ConnectionStatus.Error, "Error", false],
    [ConnectionStatus.Disabled, "Off", false],
  ])("labels a connector %s as the connections list does", async (status, label, offersSync) => {
    await renderIn({
      props: {
        open: true,
        selectedConnector: { id: "glooko", name: "Glooko", status, entriesLast24Hours: 0 },
        selectedConnectorCapabilities: { supportsManualSync: true, supportsHistoricalSync: true },
      },
    });

    await expect.element(page.getByText(label, { exact: true })).toBeVisible();
    expect(page.getByText("Healthy").elements()).toHaveLength(0);
    expect(page.getByRole("button", { name: "Sync a date range" }).elements()).toHaveLength(
      offersSync ? 1 : 0
    );
  });

  it.each([
    [{ read: ConnectorRead.Profiles, status: 400 }, " (Profiles, 400)"],
    [undefined, ""],
  ])("names the failed read %j after the error", async (stateRead, suffix) => {
    await renderIn({
      props: {
        open: true,
        selectedConnector: {
          id: "gluroo",
          name: "Gluroo",
          status: ConnectionStatus.Error,
          stateReason: ConnectorSyncReason.FetchFailed,
          stateRead,
        },
      },
    });

    await expect
      .element(
        page.getByText(
          `Nocturne could not fetch data from the service. Try again later.${suffix}`,
          { exact: true }
        )
      )
      .toBeVisible();
  });

  it("says that the source ended beside why the sync failed", async () => {
    await renderIn({
      props: {
        open: true,
        selectedConnector: {
          id: "mylife",
          name: "MyLife",
          status: ConnectionStatus.Error,
          stateReason: ConnectorSyncReason.SourceUnreachable,
          sourceEnd: ConnectorSourceEnd.MyLifeCloud,
        },
        selectedConnectorCapabilities: { supportsManualSync: true, supportsHistoricalSync: true },
      },
    });

    await expect
      .element(page.getByText(/The service did not answer.*mylife Cloud ends/))
      .toBeVisible();
  });

  it("says a stalled connector brings no new readings, and still offers a sync", async () => {
    await renderIn({
      props: {
        open: true,
        selectedConnector: {
          id: "dexcom",
          name: "Dexcom",
          status: ConnectionStatus.Stopped,
          stateReason: ConnectorSyncReason.Stalled,
        },
        selectedConnectorCapabilities: {
          supportsManualSync: true,
          supportsHistoricalSync: true,
        },
      },
    });

    await expect.element(page.getByText("No new readings").first()).toBeVisible();
    await expect
      .element(
        page.getByText("The sync works, but the source sends no glucose readings.", {
          exact: false,
        })
      )
      .toBeVisible();
    expect(page.getByText("The sync stopped getting data.").elements()).toHaveLength(0);
    await expect.element(page.getByRole("button", { name: "Sync a date range" })).toBeVisible();
  });

  it("offers the manual sync controls to a caretaker, who sets up data sources", async () => {
    pageState.data = {
      effectivePermissions: ["glucose.read", "treatments.readwrite", "connectors.readwrite"],
    };

    await renderIn({
      props: {
        open: true,
        selectedConnector: {
          id: "nightscout",
          name: "Nightscout",
          status: ConnectionStatus.Active,
        },
        selectedConnectorCapabilities: {
          supportsManualSync: true,
          supportsHistoricalSync: true,
        },
      },
    });

    await expect.element(page.getByRole("button", { name: "Sync a date range" })).toBeVisible();
  });

  it("offers the manual sync controls to an owner holding the wildcard scope", async () => {
    pageState.data = { effectivePermissions: ["*"] };

    await renderIn({
      props: {
        open: true,
        selectedConnector: {
          id: "nightscout",
          name: "Nightscout",
          status: ConnectionStatus.Active,
        },
        selectedConnectorCapabilities: {
          supportsManualSync: true,
          supportsHistoricalSync: true,
        },
      },
    });

    await expect.element(page.getByRole("button", { name: "Sync a date range" })).toBeVisible();
  });

  /** The command validates its payload against this schema before it syncs. */
  it("passes a range the command's schema accepts", async () => {
    await renderDialog();

    await page.getByRole("button", { name: "Sync a date range" }).click();

    expect(onSync).toHaveBeenCalledTimes(1);
    const [connectorId, request] = onSync.mock.calls[0];
    expect(connectorId).toBe("nightscout");
    expect(SyncRequestSchema.safeParse(request).error?.issues ?? []).toEqual([]);
    expect(request).toMatchObject({
      from: expect.stringMatching(/^\d{4}-\d{2}-\d{2}T/),
      to: expect.stringMatching(/^\d{4}-\d{2}-\d{2}T/),
    });
    expect(request).not.toHaveProperty("dataTypes");
  });

  it("passes the range the person chose", async () => {
    await renderDialog();

    await page.getByLabelText("From").fill("2026-01-02T03:04");
    await page.getByLabelText("To").fill("2026-01-05T06:07");
    await page.getByRole("button", { name: "Sync a date range" }).click();

    expect(onSync).toHaveBeenCalledWith("nightscout", {
      from: new Date("2026-01-02T03:04").toISOString(),
      to: new Date("2026-01-05T06:07").toISOString(),
    });
  });

  it("passes an empty request for a connector with no historical sync", async () => {
    await renderDialog({ supportsHistoricalSync: false });

    await page.getByRole("button", { name: "Sync recent data" }).click();

    expect(onSync).toHaveBeenCalledWith("nightscout", {});
  });

  it("passes the range and only food as the data type for a food download", async () => {
    await renderDialog({ id: "myfitnesspal" });

    await page.getByRole("button", { name: "Download food definitions" }).click();

    expect(onSync).toHaveBeenCalledTimes(1);
    const [connectorId, request] = onSync.mock.calls[0];
    expect(connectorId).toBe("myfitnesspal");
    expect(SyncRequestSchema.safeParse(request).error?.issues ?? []).toEqual([]);
    expect(request.dataTypes).toEqual([SyncDataType.Food]);
    expect(request.from).toEqual(expect.stringMatching(/^\d{4}-\d{2}-\d{2}T/));
    expect(request.to).toEqual(expect.stringMatching(/^\d{4}-\d{2}-\d{2}T/));
  });

  describe("a range that does not start before it ends", () => {
    const reason = "The start date must be before the end date.";
    const rangeButton = () => page.getByRole("button", { name: "Sync a date range" });
    const foodButton = () => page.getByRole("button", { name: "Download food definitions" });

    it("disables both sync buttons and says why before any click, until the range is fixed", async () => {
      await renderDialog({ id: "myfitnesspal" });

      await expect.element(rangeButton()).toBeEnabled();
      await expect.element(foodButton()).toBeEnabled();
      expect(page.getByText(reason).elements()).toHaveLength(0);

      await page.getByLabelText("From").fill("2030-01-02T10:00");
      await page.getByLabelText("To").fill("2030-01-01T10:00");

      await expect.element(page.getByText(reason)).toBeVisible();
      await expect.element(rangeButton()).toBeDisabled();
      await expect.element(foodButton()).toBeDisabled();
      await expect.element(rangeButton()).toHaveAccessibleDescription(reason);
      await expect.element(foodButton()).toHaveAccessibleDescription(reason);

      await page.getByLabelText("From").fill("2030-01-01T09:00");

      await expect.element(rangeButton()).toBeEnabled();
      await expect.element(foodButton()).toBeEnabled();
      expect(page.getByText(reason).elements()).toHaveLength(0);
    });

    it("does not block a connector that has no date range to fix", async () => {
      const connector = {
        id: "nightscout",
        name: "Nightscout",
        status: ConnectionStatus.Active,
      };
      const propsFor = (supportsHistoricalSync: boolean) => ({
        component: ConnectorDetailsDialog,
        componentProps: {
          open: true,
          onSync,
          selectedConnector: connector,
          selectedConnectorCapabilities: {
            supportsManualSync: true,
            supportsHistoricalSync,
          },
        },
      });
      const screen = await render(WithTooltipProvider, { props: propsFor(true) });

      await page.getByLabelText("From").fill("2030-01-02T10:00");
      await page.getByLabelText("To").fill("2030-01-01T10:00");
      await expect.element(rangeButton()).toBeDisabled();

      await screen.rerender(propsFor(false));

      const recent = page.getByRole("button", { name: "Sync recent data" });
      await expect.element(recent).toBeEnabled();
      await expect.element(recent).not.toHaveAttribute("aria-describedby");
      expect(page.getByText(reason).elements()).toHaveLength(0);
    });

    it("refuses a range of one instant, as the server does", async () => {
      await renderDialog();

      await page.getByLabelText("From").fill("2030-01-01T10:00");
      await page.getByLabelText("To").fill("2030-01-01T10:00");

      await expect.element(page.getByText(reason)).toBeVisible();
      await expect.element(rangeButton()).toBeDisabled();
    });
  });

  it("disables both sync buttons while a manual sync runs, and says why", async () => {
    await renderDialog({ manualSyncRunning: true, id: "myfitnesspal" });

    await expect.element(page.getByRole("button", { name: "Sync a date range" })).toBeDisabled();
    await expect
      .element(page.getByRole("button", { name: "Download food definitions" }))
      .toBeDisabled();
    await expect
      .element(page.getByText("Another sync is running. Wait for it to end."))
      .toBeVisible();
  });

  it("disables both sync buttons while a run of this connector is in progress, and says why", async () => {
    await renderDialog({ syncing: true, id: "myfitnesspal" });

    await expect.element(page.getByRole("button", { name: "Sync a date range" })).toBeDisabled();
    await expect
      .element(page.getByRole("button", { name: "Download food definitions" }))
      .toBeDisabled();
    await expect
      .element(page.getByText("Another sync is running. Wait for it to end."))
      .toBeVisible();
  });

  it("shows the reason once, above both sync sections", async () => {
    await renderDialog({ manualSyncRunning: true, id: "myfitnesspal" });

    await expect
      .element(page.getByText("Another sync is running. Wait for it to end."))
      .toBeVisible();
    expect(page.getByText("Another sync is running. Wait for it to end.").elements()).toHaveLength(
      1
    );
  });

  it.each(["From", "To"])(
    "disables both sync buttons, with the reason, while the %s date is empty",
    async (label) => {
      await renderDialog({ id: "myfitnesspal" });

      await page.getByLabelText(label).fill("");

      await expect.element(page.getByRole("button", { name: "Sync a date range" })).toBeDisabled();
      await expect
        .element(page.getByRole("button", { name: "Download food definitions" }))
        .toBeDisabled();
      await expect.element(page.getByText("Enter a start date and an end date.")).toBeVisible();
      expect(onSync).not.toHaveBeenCalled();
    }
  );

  it("enables the sync buttons again once the date is entered", async () => {
    await renderDialog({ id: "myfitnesspal" });
    await page.getByLabelText("From").fill("");

    await page.getByLabelText("From").fill("2026-01-02T03:04");

    await expect.element(page.getByRole("button", { name: "Sync a date range" })).toBeEnabled();
    await expect
      .element(page.getByRole("button", { name: "Download food definitions" }))
      .toBeEnabled();
    expect(page.getByText("Enter a start date and an end date.").elements()).toHaveLength(0);
  });

  it("enables the sync buttons and gives no reason when no manual sync runs", async () => {
    await renderDialog({ id: "myfitnesspal" });

    await expect.element(page.getByRole("button", { name: "Sync a date range" })).toBeEnabled();
    await expect
      .element(page.getByRole("button", { name: "Download food definitions" }))
      .toBeEnabled();
    expect(page.getByText("Another sync is running. Wait for it to end.").elements()).toHaveLength(
      0
    );
  });

  describe("history reach", () => {
    async function renderWithReach(
      supportsHistoricalSync: boolean,
      historyReach: { unit: HistoryReachUnit; amount: number }
    ) {
      await renderIn({
        props: {
          open: true,
          selectedConnector: {
            id: "dexcom",
            name: "Dexcom",
            status: ConnectionStatus.Active,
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
      await renderWithReach(false, { unit: HistoryReachUnit.Hours, amount: 12 });

      await expect
        .element(page.getByText("Historical sync is not supported for this connector."))
        .toBeVisible();
      expect(page.getByText("A date range with no start date").elements()).toHaveLength(0);
    });

    it("words the reach of a connector with historical sync", async () => {
      await renderWithReach(true, { unit: HistoryReachUnit.Months, amount: 6 });

      await expect
        .element(page.getByText("A date range with no start date gets the last 6 months of data."))
        .toBeVisible();
    });

    it("uses the singular for one unit", async () => {
      await renderWithReach(true, { unit: HistoryReachUnit.Days, amount: 1 });

      await expect
        .element(page.getByText("A date range with no start date gets the last 1 day of data."))
        .toBeVisible();
    });

    it("words the reach of a connector that serves its whole history", async () => {
      await renderWithReach(true, { unit: HistoryReachUnit.Whole, amount: 0 });

      await expect
        .element(page.getByText("A date range with no start date gets all of the history."))
        .toBeVisible();
    });
  });

  describe("a paused write-back", () => {
    async function renderPaused(
      writeBackPause: ConnectorWriteBackPause | undefined,
      status = ConnectionStatus.Active,
      lastSuccessfulSync: string | undefined = "2026-12-01T00:00:00Z"
    ) {
      await renderIn({
        props: {
          open: true,
          selectedConnector: {
            id: "nightscout",
            name: "Nightscout",
            status,
            lastSuccessfulSync,
            lastSyncAttempt: "2026-12-01T00:00:00Z",
            writeBackPause,
          },
          selectedConnectorCapabilities: {
            supportsManualSync: true,
            supportsHistoricalSync: true,
          },
        },
      });
    }

    it("says a blank secret is needed, and that reading still works", async () => {
      await renderPaused(ConnectorWriteBackPause.NeedsApiSecret);

      await expect.element(page.getByText("Write-back is paused", { exact: true })).toBeVisible();
      await expect
        .element(page.getByText("because no API secret is set", { exact: false }))
        .toBeVisible();
      await expect
        .element(
          page.getByText("Reading from the source still works.", {
            exact: false,
          })
        )
        .toBeVisible();
      await expect.element(page.getByText("Active", { exact: true })).toBeVisible();
    });

    it("does not say reading works before the first sync, and shows the attempt", async () => {
      await renderPaused(ConnectorWriteBackPause.NeedsApiSecret, ConnectionStatus.Quiet, "");

      await expect.element(page.getByText("Write-back is paused", { exact: true })).toBeVisible();
      expect(page.getByText("Reading from the source still works.").elements()).toHaveLength(0);
      await expect.element(page.getByText("Last sync attempt")).toBeVisible();
    });

    it("does not say reading works when the connector is in error", async () => {
      await renderPaused(ConnectorWriteBackPause.NeedsApiSecret, ConnectionStatus.Error);

      await expect.element(page.getByText("Write-back is paused", { exact: true })).toBeVisible();
      expect(
        page.getByText("Reading from the source still works.", { exact: false }).elements()
      ).toHaveLength(0);
    });

    it("says a wrong secret was refused", async () => {
      await renderPaused(ConnectorWriteBackPause.ApiSecretRefused);

      await expect
        .element(
          page.getByText("The source refused the API secret.", {
            exact: false,
          })
        )
        .toBeVisible();
      expect(
        page.getByText("because no API secret is set", { exact: false }).elements()
      ).toHaveLength(0);
    });

    it("says nothing when write-back is not paused", async () => {
      await renderPaused(undefined);

      await expect.element(page.getByText("Active", { exact: true })).toBeVisible();
      expect(page.getByText("Write-back is paused", { exact: true }).elements()).toHaveLength(0);
    });
  });
});
