import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect } from "vitest";
import {
  AapsSettingsNotPermitted,
  ConnectionDirection,
  ConnectionKind,
  ConnectionStatus,
  ConnectorRead,
  ConnectorSourceEnd,
  ConnectorSyncReason,
  type Connection,
} from "@nocturne/api-client";
import ConnectionRow from "./ConnectionRow.svelte";

const connection: Connection = {
  id: "connector:dexcom",
  kind: ConnectionKind.Connector,
  direction: ConnectionDirection.Fetches,
  status: ConnectionStatus.Active,
  name: "Dexcom Share",
  totalRecords: 12,
  credentials: [],
  streams: [],
};

describe("ConnectionRow", () => {
  it.each([
    [1, "1 record in the last 30 days"],
    [1200, "1,200 records in the last 30 days"],
  ])("counts %i of its records", async (totalRecords, text) => {
    await render(ConnectionRow, {
      connection: { ...connection, totalRecords },
      windowDays: 30,
      onclick: () => {},
    });

    await expect.element(page.getByText(text)).toBeVisible();
  });

  it("places the status beside the chevron, outside the text column", async () => {
    await render(ConnectionRow, { connection, windowDays: 30, onclick: () => {} });

    const row = page.getByRole("button", { name: /Dexcom Share/ });
    await expect.element(row).toBeVisible();

    const status = page.getByText("Active", { exact: true }).element();
    const name = page.getByText("Dexcom Share", { exact: true }).element();
    const rowElement = row.element();

    const statusItem = [...rowElement.children].find((child) => child.contains(status));
    const textColumn = [...rowElement.children].find((child) => child.contains(name));

    expect(statusItem).toBeDefined();
    expect(textColumn).toBeDefined();
    expect(statusItem).not.toBe(textColumn);
    expect(textColumn!.contains(status)).toBe(false);
    expect(statusItem!.nextElementSibling?.classList.contains("lucide-chevron-right")).toBe(true);
  });

  it("names a type the token of the connector has no right to read", async () => {
    await render(ConnectionRow, {
      connection: { ...connection, typesNotPermitted: ["Sleep"] },
      windowDays: 30,
      onclick: () => {},
    });

    await expect
      .element(page.getByText(/The token has no right to read sleep sessions/))
      .toBeVisible();
    await expect.element(page.getByText("Active", { exact: true })).toBeVisible();
  });

  it("says what the site of the connector does not give, without the steps", async () => {
    await render(ConnectionRow, {
      connection: { ...connection, aapsSettingsNotPermitted: AapsSettingsNotPermitted.NoToken },
      windowDays: 30,
      onclick: () => {},
    });

    await expect.element(page.getByText(/this connector has none/)).toBeVisible();
    expect(page.getByText(/Admin Tools/).elements()).toHaveLength(0);
  });

  it.each([
    [{ read: ConnectorRead.Profiles, status: 400 }, "Try again later. (Profiles, 400)"],
    [{ read: ConnectorRead.Profiles }, "Try again later. (Profiles)"],
    [undefined, "Try again later."],
  ])("names the read %j that failed after the error", async (errorRead, ending) => {
    await render(ConnectionRow, {
      connection: {
        ...connection,
        status: ConnectionStatus.Error,
        errorReason: ConnectorSyncReason.FetchFailed,
        errorRead,
      },
      windowDays: 30,
      onclick: () => {},
    });

    await expect
      .element(
        page.getByText(`Nocturne could not fetch data from the service. ${ending}`, { exact: true })
      )
      .toBeVisible();
  });

  it("says that the source ended beside why the sync failed", async () => {
    await render(ConnectionRow, {
      connection: {
        ...connection,
        status: ConnectionStatus.Error,
        errorReason: ConnectorSyncReason.SourceUnreachable,
        sourceEnd: ConnectorSourceEnd.MyLifeCloud,
      },
      windowDays: 30,
      onclick: () => {},
    });

    await expect
      .element(page.getByText(/The service did not answer.*mylife Cloud ends/))
      .toBeVisible();
  });

  it.each([
    [{ doses: 2, records: 4 }, "Nocturne could not read 2 doses."],
    [{ basalPrograms: [{ name: "Day" }], records: 4 }, "Nocturne could not read a basal program."],
    [{ records: 4 }, "Nocturne could not read some records."],
  ])("names the most serious of what the connector could not read: %o", async (unread, text) => {
    await render(ConnectionRow, { connection, windowDays: 30, unread, onclick: () => {} });

    await expect.element(page.getByText(text)).toBeVisible();
    expect(page.getByText(/could not read/).elements()).toHaveLength(1);
  });

  it("says nothing when the connector read everything", async () => {
    await render(ConnectionRow, { connection, windowDays: 30, onclick: () => {} });

    expect(page.getByText(/could not read/).elements()).toHaveLength(0);
  });
});
