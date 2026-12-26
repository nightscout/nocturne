import { ConnectorRead, ConnectorSourceEnd, ConnectorSyncReason } from "#lib/api/index.js";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect } from "vitest";
import { page as pageState } from "$app/state";
import { SyncDataType, SyncPhase, type SyncResult } from "@nocturne/api-client";
import type { SyncProgressEvent } from "#lib/websocket/types.js";

import ManualSyncDialog from "./ManualSyncDialog.svelte";

async function renderDialog(
  manualSyncResults: Record<string, SyncResult> | null,
  isManualSyncing = false
) {
  await render(ManualSyncDialog, {
    props: {
      open: true,
      isManualSyncing,
      manualSyncResults,
      connectorIds: [],
      syncProgressByConnector: {},
      connectorNames: { dexcom: "Dexcom Share" },
    },
  });
}

describe("ManualSyncDialog", () => {
  it("names each connector, and falls back to the id it has no name for", async () => {
    await renderDialog({
      dexcom: { success: true },
      libre: { success: true },
    });

    await expect.element(page.getByRole("heading", { name: "Sync results" })).toBeVisible();
    await expect.element(page.getByText("Dexcom Share")).toBeVisible();
    await expect.element(page.getByText("libre", { exact: true })).toBeVisible();
    await expect.element(page.getByText("dexcom", { exact: true })).not.toBeInTheDocument();
  });

  it("titles a running sync as running", async () => {
    await renderDialog(null, true);

    await expect.element(page.getByRole("heading", { name: "Syncing connectors" })).toBeVisible();
  });

  it("shows each connector's server-measured duration", async () => {
    await renderDialog({
      dexcom: { success: true, durationMs: 1250 },
      libre: { success: true, durationMs: 80 },
    });

    await expect.element(page.getByText("1250ms")).toBeVisible();
    await expect.element(page.getByText("80ms")).toBeVisible();
    await expect.element(page.getByText("2 of 2 connectors synced")).toBeVisible();
  });

  it("shows no duration for a connector the server did not time", async () => {
    await renderDialog({
      dexcom: {
        success: false,
        reason: ConnectorSyncReason.SignInFailed,
        message: "raw vendor text",
      },
    });

    await expect
      .element(page.getByText("Sign-in to the connector failed. Check the connector settings."))
      .toBeVisible();
    expect(page.getByText("raw vendor text").elements()).toHaveLength(0);
    await expect.element(page.getByText(/\dms$/)).not.toBeInTheDocument();
  });

  it("names the read that failed and the number of the answer", async () => {
    await renderDialog({
      gluroo: {
        success: false,
        reason: ConnectorSyncReason.FetchFailed,
        failedRead: { read: ConnectorRead.Profiles, status: 400 },
      },
    });

    await expect.element(page.getByText("(Profiles, 400)")).toBeVisible();
  });

  it("says that the source ended beside why the sync failed", async () => {
    await renderDialog({
      dexcom: {
        success: false,
        reason: ConnectorSyncReason.SourceUnreachable,
        sourceEnd: ConnectorSourceEnd.MyLifeCloud,
      },
    });

    await expect
      .element(page.getByText(/The service did not answer.*mylife Cloud ends/))
      .toBeVisible();
  });

  it("reports a partial outcome with the failed connector's message", async () => {
    await renderDialog({
      dexcom: { success: true, durationMs: 900 },
      libre: { success: false, reason: ConnectorSyncReason.RequestRefused, durationMs: 40 },
    });

    await expect.element(page.getByText("Sync finished with 1 failed")).toBeVisible();
    await expect
      .element(
        page.getByText(
          "Nocturne did not send the request to the service. Check the connector settings."
        )
      )
      .toBeVisible();
    await expect.element(page.getByText("40ms")).toBeVisible();
  });

  it("counts only what was saved when the save of another kind of data failed", async () => {
    await renderDialog({
      dexcom: {
        success: false,
        reason: ConnectorSyncReason.PublishFailed,
        errors: ["Boluses publish failed"],
        itemsSynced: { Glucose: 288, Boluses: 0 },
      },
    });

    await expect
      .element(page.getByText("Nocturne could not save the data it fetched. Try again later."))
      .toBeVisible();
    await expect.element(page.getByText("288 items synced")).toBeVisible();
  });

  it("reports a zero count for a failed sync that landed nothing", async () => {
    await renderDialog({
      dexcom: {
        success: false,
        reason: ConnectorSyncReason.FetchFailed,
        errors: ["Failed to fetch Glucose"],
        itemsSynced: { Glucose: 0 },
      },
    });

    await expect.element(page.getByText("0 items synced")).toBeVisible();
  });

  it("reports the count a successful sync landed", async () => {
    await renderDialog({
      dexcom: { success: true, errors: [], itemsSynced: { Glucose: 288 } },
    });

    await expect.element(page.getByText("288 items synced")).toBeVisible();
  });

  it("words a count of one in the singular", async () => {
    await renderDialog({
      dexcom: { success: true, itemsSynced: { Glucose: 1 } },
    });

    await expect.element(page.getByText("1 item synced")).toBeVisible();
  });

  it("reports the count of each connector on its own line", async () => {
    await renderDialog({
      dexcom: { success: true, itemsSynced: { Glucose: 288 } },
      libre: { success: true, itemsSynced: { Glucose: 5 } },
    });

    await expect.element(page.getByText("288 items synced")).toBeVisible();
    await expect.element(page.getByText("5 items synced")).toBeVisible();
  });

  it("states no count for a result that carries none", async () => {
    await renderDialog({ dexcom: { success: true } });

    await expect.element(page.getByText("Dexcom Share")).toBeVisible();
    await expect.element(page.getByText(/items? synced/)).not.toBeInTheDocument();
  });

  // A re-sync of records the user deleted fetches them and writes none. Showing only the
  // fetched count would present that as a clean success.
  it("says how many records were skipped because the user had deleted them", async () => {
    await renderDialog({
      dexcom: {
        success: true,
        itemsSynced: { Glucose: 4210 },
        itemsSkipped: 412,
      },
    });

    await expect.element(page.getByText(/412 records were not added again/)).toBeVisible();
  });

  // A refused record was answered but not stored; without the count the sync reads as clean.
  it("says how many records could not be stored and where they are kept", async () => {
    pageState.data = { user: { name: "Anna" }, effectivePermissions: ["tenant.settings"] };
    await renderDialog({
      dexcom: {
        success: true,
        itemsSynced: { Boluses: 40 },
        itemsRefused: 2,
      },
    });

    await expect.element(page.getByText(/2 records could not be stored/)).toBeVisible();
    await expect.element(page.getByRole("link", { name: "Rejected uploads" })).toBeVisible();
  });

  it("says how many records the source holds in a form Nocturne could not read", async () => {
    await renderDialog({
      dexcom: {
        success: true,
        itemsSynced: { Food: 12 },
        itemsUnreadable: 1,
      },
    });

    await expect
      .element(page.getByText(/1 record was not added because Nocturne could not read it/))
      .toBeVisible();
  });

  it("says how many doses were not taken because the source's amount could not be read", async () => {
    await renderDialog({
      dexcom: {
        success: true,
        itemsSynced: { Boluses: 12 },
        dosesUnreadable: 1,
      },
    });

    await expect
      .element(
        page.getByText(
          /1 dose was not added or updated because Nocturne could not read the amount or the time/
        )
      )
      .toBeVisible();
  });

  it("names the days the source did not answer for", async () => {
    await renderDialog({
      tandem: {
        success: true,
        itemsSynced: { Boluses: 12 },
        unansweredDays: [{ from: "2026-03-29", through: "2026-04-25" }],
      },
    });

    await expect.element(page.getByText(/The source did not send the data for/)).toBeVisible();
  });

  it("names a type the token has no right to read under a good sync", async () => {
    await renderDialog({
      dexcom: {
        success: true,
        itemsSynced: { Glucose: 3 },
        typesNotPermitted: [SyncDataType.Sleep],
      },
    });

    await expect
      .element(page.getByText(/The token has no right to read sleep sessions/))
      .toBeVisible();
  });

  it("says that the next syncs get what a sync left out", async () => {
    await renderDialog({
      nightscout: {
        success: true,
        itemsSynced: { Glucose: 10 },
        historyToCome: {
          from: new Date(2026, 4, 1).toISOString(),
          to: new Date(2026, 4, 15).toISOString(),
        },
      },
    });

    await expect.element(page.getByText(/^In the next syncs, Nocturne gets/)).toBeVisible();
  });

  it("says how many records another source holds", async () => {
    await renderDialog({
      dexcom: {
        success: true,
        itemsSynced: { StateSpans: 10 },
        itemsHeldByAnotherSource: 2,
      },
    });

    await expect
      .element(
        page.getByText(
          /2 records were not added because records from another source have the same IDs/
        )
      )
      .toBeVisible();
  });

  it("mentions no other source when no record is held", async () => {
    await renderDialog({
      dexcom: {
        success: true,
        itemsSynced: { StateSpans: 10 },
        itemsHeldByAnotherSource: 0,
      },
    });

    await expect.element(page.getByText("10 items synced")).toBeVisible();
    await expect.element(page.getByText(/another source/)).not.toBeInTheDocument();
  });

  it("mentions no skipped records when nothing was skipped", async () => {
    await renderDialog({
      dexcom: {
        success: true,
        itemsSynced: { Glucose: 288 },
        itemsSkipped: 0,
        itemsRefused: 0,
      },
    });

    await expect.element(page.getByText("288 items synced")).toBeVisible();
    await expect.element(page.getByText(/because you had deleted/)).not.toBeInTheDocument();
    await expect.element(page.getByText(/could not be stored/)).not.toBeInTheDocument();
  });

  it("says there is nothing to sync when no connectors ran", async () => {
    await renderDialog({});

    await expect.element(page.getByText("Nothing to sync")).toBeVisible();
  });
});

function progress(
  connectorId: string,
  messageType: SyncProgressEvent["messageType"],
  phase: SyncProgressEvent["phase"] = SyncPhase.Syncing
): SyncProgressEvent {
  return {
    connectorId,
    connectorName: connectorId,
    phase,
    errorMessage: null,
    timestamp: new Date().toISOString(),
    messageType,
    messageParams: null,
  };
}

async function renderRunning(
  connectorIds: string[],
  syncProgressByConnector: Record<string, SyncProgressEvent>
) {
  await render(ManualSyncDialog, {
    props: {
      open: true,
      isManualSyncing: true,
      manualSyncResults: null,
      connectorIds,
      syncProgressByConnector,
      connectorNames: { dexcom: "Dexcom Share", libre: "Libre" },
    },
  });
}

describe("ManualSyncDialog progress", () => {
  it("shows only the connector the person started while another syncs", async () => {
    await renderRunning(["dexcom"], {
      dexcom: progress("dexcom", "Authenticating"),
      libre: progress("libre", "FetchingData"),
    });

    await expect.element(page.getByText("Dexcom Share")).toBeVisible();
    await expect.element(page.getByText("Authenticating...")).toBeVisible();
    await expect.element(page.getByText("Libre")).not.toBeInTheDocument();
    await expect.element(page.getByText(/Fetching data/)).not.toBeInTheDocument();
  });

  it("shows one line per connector, each with its own phase", async () => {
    await renderRunning(["dexcom", "libre"], {
      dexcom: progress("dexcom", "SyncComplete", SyncPhase.Completed),
      libre: progress("libre", "Authenticating"),
    });

    const lines = page.getByRole("list", { name: "Sync progress" }).getByRole("listitem");
    await expect.element(lines.nth(0)).toMatchTextContent("Dexcom Share");
    await expect.element(lines.nth(0)).toMatchTextContent("Sync complete");
    await expect.element(lines.nth(1)).toMatchTextContent("Libre");
    await expect.element(lines.nth(1)).toMatchTextContent("Authenticating...");
  });

  it("keeps a finished connector's line after its progress is cleared", async () => {
    const { rerender } = await render(ManualSyncDialog, {
      props: {
        open: true,
        isManualSyncing: true,
        manualSyncResults: null,
        connectorIds: ["dexcom", "libre"],
        syncProgressByConnector: {
          dexcom: progress("dexcom", "SyncComplete", SyncPhase.Completed),
        },
        connectorNames: { dexcom: "Dexcom Share", libre: "Libre" },
      },
    });
    await expect.element(page.getByText("Sync complete")).toBeVisible();

    await rerender({
      syncProgressByConnector: { libre: progress("libre", "FetchingData") },
    });

    await expect.element(page.getByText("Sync complete")).toBeVisible();
    await expect.element(page.getByText(/Fetching data/)).toBeVisible();
  });

  it("says a started connector with no progress yet is waiting", async () => {
    await renderRunning(["dexcom"], {});

    await expect.element(page.getByText("Waiting...")).toBeVisible();
  });

  it("shows a connector as waiting when its only event is from an earlier run", async () => {
    const old = progress("libre", "SyncComplete", SyncPhase.Completed);
    await render(ManualSyncDialog, {
      props: {
        open: true,
        isManualSyncing: true,
        manualSyncResults: null,
        connectorIds: ["dexcom", "libre"],
        syncProgressByConnector: { libre: old },
        progressAtStart: { libre: old },
        connectorNames: { dexcom: "Dexcom Share", libre: "Libre" },
      },
    });

    const lines = page.getByRole("list", { name: "Sync progress" }).getByRole("listitem");
    await expect.element(lines.nth(1)).toMatchTextContent("Waiting...");
    await expect.element(lines.nth(1)).not.toMatchTextContent("Sync complete");
  });

  it("drops what an earlier run showed when a new run starts", async () => {
    const first = progress("libre", "SyncComplete", SyncPhase.Completed);
    const { rerender } = await render(ManualSyncDialog, {
      props: {
        open: true,
        isManualSyncing: true,
        manualSyncResults: null,
        connectorIds: ["libre"],
        syncProgressByConnector: { libre: first },
        progressAtStart: {},
        connectorNames: { libre: "Libre" },
      },
    });
    await expect.element(page.getByText("Sync complete")).toBeVisible();

    await rerender({ progressAtStart: { libre: first } });

    await expect.element(page.getByText("Waiting...")).toBeVisible();
    await expect.element(page.getByText("Sync complete")).not.toBeInTheDocument();

    await rerender({
      syncProgressByConnector: { libre: progress("libre", "Authenticating") },
    });
    await expect.element(page.getByText("Authenticating...")).toBeVisible();
  });

  it("marks a finished line with its outcome and a running line as running", async () => {
    await renderRunning(["dexcom", "libre"], {
      dexcom: progress("dexcom", "SyncComplete", SyncPhase.Completed),
      libre: progress("libre", "Authenticating"),
    });

    const lines = page.getByRole("list", { name: "Sync progress" }).getByRole("listitem");
    await expect.element(lines.nth(1)).toMatchTextContent("Authenticating...");
    expect(lines.nth(0).element().querySelector(".animate-spin")).toBeNull();
    expect(lines.nth(1).element().querySelector(".animate-spin")).not.toBeNull();
  });
});
