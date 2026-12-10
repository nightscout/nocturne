import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect } from "vitest";
import {
  ConnectionDirection,
  ConnectionKind,
  ConnectionStatus,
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
  it("places the status beside the chevron, outside the text column", async () => {
    render(ConnectionRow, { connection, windowDays: 30, onclick: () => {} });

    const row = page.getByRole("button", { name: /Dexcom Share/ });
    await expect.element(row).toBeVisible();

    const status = page.getByText("Active", { exact: true }).element();
    const name = page.getByText("Dexcom Share", { exact: true }).element();
    const rowElement = row.element();

    const statusItem = [...rowElement.children].find((child) =>
      child.contains(status)
    );
    const textColumn = [...rowElement.children].find((child) =>
      child.contains(name)
    );

    expect(statusItem).toBeDefined();
    expect(textColumn).toBeDefined();
    expect(statusItem).not.toBe(textColumn);
    expect(textColumn!.contains(status)).toBe(false);
    expect(
      statusItem!.nextElementSibling?.classList.contains("lucide-chevron-right")
    ).toBe(true);
  });
});
