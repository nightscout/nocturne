import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { render } from "vitest-browser-svelte";
import { page as browser } from "vitest/browser";
import { describe, it, expect, beforeEach, vi } from "vitest";
import { page } from "$app/state";
import { ConnectorSourceEnd, ConnectorSyncReason, type SyncResult } from "@nocturne/api-client";

let sentPayload: unknown;
let resetImpl: () => Promise<SyncResult>;
let supportedDataTypes: string[] | undefined;

vi.mock("#lib/api/generated/services.generated.remote.js", () => ({
  getConnectorCapabilities: () =>
    remoteQuery(() => ({ supportedDataTypes, supportsHistoricalSync: true })),
  resetConnectorCursor: (payload: unknown) => {
    sentPayload = payload;
    return resetImpl();
  },
}));

let readsFrom: string | undefined;

vi.mock("#lib/api/generated/glookoModes.generated.remote.js", () => ({
  getGlookoMode: () => remoteQuery(() => ({ readsFrom })),
}));

import RepullHistoryCard from "./RepullHistoryCard.svelte";

const ok: SyncResult = {
  success: true,
  message: "Done",
  itemsSynced: { Glucose: 412 },
  errors: [],
};

async function renderCard(connectorId = "nightscout") {
  return render(RepullHistoryCard, { props: { connectorId } });
}

describe("RepullHistoryCard", () => {
  beforeEach(() => {
    sentPayload = undefined;
    resetImpl = async () => ok;
    supportedDataTypes = ["Glucose", "Boluses"];
    readsFrom = undefined;
    page.data = { effectivePermissions: ["admin"] };
  });

  it("offers nothing to someone the API would refuse", async () => {
    // reset-cursor is [RequireAdmin]; an ordinary member opening their connector's page would
    // otherwise be handed a button whose only outcome is a 403.
    page.data = { effectivePermissions: ["glucose.read"] };
    await renderCard();

    await expect.element(browser.getByTestId("repull-history")).not.toBeInTheDocument();
  });

  it("offers the control to an admin", async () => {
    await renderCard();

    await expect.element(browser.getByTestId("repull-history")).toBeVisible();
  });

  it("reads a wildcard grant as admin", async () => {
    page.data = { effectivePermissions: ["*"] };
    await renderCard();

    await expect.element(browser.getByTestId("repull-history")).toBeVisible();
  });

  it("holds the re-pull back until a start date is chosen", async () => {
    // An unbounded re-pull is the one shape the synchronous endpoint cannot be trusted with,
    // so the date is the gate rather than a default.
    await renderCard();

    await expect.element(browser.getByTestId("repull-history-start")).toBeDisabled();
  });

  it("sends the chosen date and only the kinds of data still ticked", async () => {
    await renderCard();

    await browser.getByLabelText("Download from").fill("2026-07-01");
    await browser.getByTestId("repull-type-Boluses").click();
    await browser.getByTestId("repull-history-start").click();
    await browser.getByRole("button", { name: "Download history" }).last().click();

    await vi.waitFor(() => expect(sentPayload).toBeDefined());
    expect(sentPayload).toEqual({
      id: "nightscout",
      request: {
        from: "2026-07-01T00:00:00.000Z",
        dataTypes: ["Glucose"],
      },
    });
  });

  it("reports what the re-pull brought back", async () => {
    await renderCard();

    await browser.getByLabelText("Download from").fill("2026-07-01");
    await browser.getByTestId("repull-history-start").click();
    await browser.getByRole("button", { name: "Download history" }).last().click();

    await expect.element(browser.getByText("Glucose: 412")).toBeVisible();
  });

  it("shows how much a re-pull stored before it was cut short", async () => {
    resetImpl = async () => ({
      success: false,
      reason: ConnectorSyncReason.SyncCutShort,
      itemsSynced: { Glucose: 400, Boluses: 12 },
    });
    await renderCard();

    await browser.getByLabelText("Download from").fill("2026-07-01");
    await browser.getByTestId("repull-history-start").click();
    await browser.getByRole("button", { name: "Download history" }).last().click();

    await expect.element(browser.getByText("412 items synced")).toBeVisible();
  });

  it("says that the source ended beside why the download failed", async () => {
    resetImpl = async () => ({
      success: false,
      reason: ConnectorSyncReason.SourceUnreachable,
      sourceEnd: ConnectorSourceEnd.MyLifeCloud,
    });
    await renderCard();

    await browser.getByLabelText("Download from").fill("2026-07-01");
    await browser.getByTestId("repull-history-start").click();
    await browser.getByRole("button", { name: "Download history" }).last().click();

    await expect
      .element(browser.getByText(/The service did not answer.*mylife Cloud ends/))
      .toBeVisible();
  });

  it("shows what was saved when the save of another kind of data failed", async () => {
    resetImpl = async () => ({
      success: false,
      reason: ConnectorSyncReason.PublishFailed,
      itemsSynced: { Glucose: 400, Boluses: 0 },
    });
    await renderCard();

    await browser.getByLabelText("Download from").fill("2026-07-01");
    await browser.getByTestId("repull-history-start").click();
    await browser.getByRole("button", { name: "Download history" }).last().click();

    await expect
      .element(browser.getByText("Nocturne could not save the data it fetched. Try again later."))
      .toBeVisible();
    await expect.element(browser.getByText("400 items synced")).toBeVisible();
  });

  it("says that the next syncs get what it left out", async () => {
    resetImpl = async () => ({ ...ok, historyToCome: { to: new Date(2026, 6, 1).toISOString() } });
    await renderCard();

    await browser.getByLabelText("Download from").fill("2026-07-01");
    await browser.getByTestId("repull-history-start").click();
    await browser.getByRole("button", { name: "Download history" }).last().click();

    await expect.element(browser.getByText(/^In the next syncs, Nocturne gets/)).toBeVisible();
  });

  it("says how many re-pulled records another source holds", async () => {
    resetImpl = async () => ({ ...ok, itemsHeldByAnotherSource: 3 });
    await renderCard();

    await browser.getByLabelText("Download from").fill("2026-07-01");
    await browser.getByTestId("repull-history-start").click();
    await browser.getByRole("button", { name: "Download history" }).last().click();

    await expect
      .element(
        browser.getByText(
          "3 records were not added because records from another source have the same IDs. Nocturne keeps the records from the other source."
        )
      )
      .toBeVisible();
  });

  it("mentions no other source when the re-pull held nothing back", async () => {
    await renderCard();

    await browser.getByLabelText("Download from").fill("2026-07-01");
    await browser.getByTestId("repull-history-start").click();
    await browser.getByRole("button", { name: "Download history" }).last().click();

    await expect.element(browser.getByText("Glucose: 412")).toBeVisible();
    await expect.element(browser.getByText(/another source/)).not.toBeInTheDocument();
  });

  it("offers every data type when the connector declares none", async () => {
    supportedDataTypes = undefined;
    await renderCard();

    await expect.element(browser.getByTestId("repull-type-DeviceStatus")).toBeVisible();
  });

  it("says the work may outlive the request when it fails", async () => {
    // A timed-out gateway looks exactly like a refusal from here. Telling someone to retry a
    // multi-minute re-pull that is still running is the worse of the two readings.
    resetImpl = async () => {
      throw new Error("gateway timeout");
    };
    await renderCard();

    await browser.getByLabelText("Download from").fill("2026-07-01");
    await browser.getByTestId("repull-history-start").click();
    await browser.getByRole("button", { name: "Download history" }).last().click();

    const alert = browser.getByTestId("repull-error");
    await expect.element(alert).toBeVisible();
    expect(alert.element().textContent?.replace(/\s+/g, " ")).toContain(
      "it may still be finishing on the server"
    );
  });

  it("says from which date Glooko is read when older records are of another mode", async () => {
    readsFrom = "2026-06-28T00:00:00Z";
    await renderCard("glooko");
    const limit = browser.getByTestId("repull-mode-limit");

    await browser.getByLabelText("Download from").fill("2026-06-28");
    await expect.element(limit).not.toBeInTheDocument();
    await browser.getByLabelText("Download from").fill("2026-06-27");
    await expect.element(limit).toMatchTextContent(/only from .*2026/);
  });
});
