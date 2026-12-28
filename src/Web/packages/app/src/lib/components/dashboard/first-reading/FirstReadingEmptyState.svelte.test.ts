import { ConnectorSourceEnd, ConnectorSyncReason } from "#lib/api/index.js";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect } from "vitest";
import { ConnectionStatus, type ConnectorStatusDto } from "@nocturne/api-client";
import FirstReadingEmptyState from "./FirstReadingEmptyState.svelte";

function connector(overrides: Partial<ConnectorStatusDto> = {}): ConnectorStatusDto {
  return {
    id: "dexcom",
    name: "Dexcom Share",
    hasDatabaseConfig: true,
    isEnabled: true,
    totalEntries: 0,
    ...overrides,
  };
}

describe("FirstReadingEmptyState", () => {
  it("offers the three no-connector paths when nothing is configured", async () => {
    await render(FirstReadingEmptyState, { connectors: [] });

    await expect
      .element(page.getByTestId("path-connector"))
      .toHaveAttribute("href", "/settings/connectors");
    await expect
      .element(page.getByTestId("path-uploader"))
      .toHaveAttribute("href", "/settings/connectors#api-tokens-section");
    await expect
      .element(page.getByTestId("path-migration"))
      .toHaveAttribute("href", "/settings/migration");
  });

  it("names the connector and links to the connector page when one is configured", async () => {
    await render(FirstReadingEmptyState, { connectors: [connector()] });

    await expect
      .element(page.getByText("Waiting for the first sync from Dexcom Share"))
      .toBeVisible();
    // The no-connector paths must not appear when a connector is waiting.
    await expect.element(page.getByTestId("path-migration")).not.toBeInTheDocument();
  });

  it("says a sync has not run yet when there is no sync attempt", async () => {
    await render(FirstReadingEmptyState, {
      connectors: [
        connector({
          lastSyncAttempt: undefined,
          lastSuccessfulSync: undefined,
        }),
      ],
    });

    await expect.element(page.getByTestId("connector-not-synced")).toBeVisible();
    await expect.element(page.getByTestId("connector-synced-empty")).not.toBeInTheDocument();
  });

  it("distinguishes a completed sync that fetched zero records", async () => {
    await render(FirstReadingEmptyState, {
      connectors: [
        connector({
          lastSuccessfulSync: new Date().toISOString(),
          lastSyncAttempt: new Date().toISOString(),
          totalEntries: 0,
        }),
      ],
    });

    await expect.element(page.getByTestId("connector-synced-empty")).toBeVisible();
    await expect.element(page.getByTestId("connector-not-synced")).not.toBeInTheDocument();
  });

  it("surfaces the last attempt's outcome when the connector reports one", async () => {
    await render(FirstReadingEmptyState, {
      connectors: [
        connector({
          lastSyncAttempt: new Date().toISOString(),
          stateReason: ConnectorSyncReason.SignInFailed,
        }),
      ],
    });

    await expect
      .element(page.getByTestId("connector-outcome"))
      .toMatchTextContent("Sign-in to the connector failed. Check the connector settings.");
  });

  it("says that the source ended beside why the sync failed", async () => {
    await render(FirstReadingEmptyState, {
      connectors: [
        connector({
          lastSyncAttempt: new Date().toISOString(),
          stateReason: ConnectorSyncReason.SourceUnreachable,
          sourceEnd: ConnectorSourceEnd.MyLifeCloud,
        }),
      ],
    });

    await expect
      .element(page.getByTestId("connector-outcome"))
      .toMatchTextContent(/The service did not answer.*mylife Cloud ends/);
  });

  it("shows the generic failed line for a failed row that has no stored reason", async () => {
    await render(FirstReadingEmptyState, {
      connectors: [
        connector({
          lastSyncAttempt: new Date().toISOString(),
          status: ConnectionStatus.Error,
        }),
      ],
    });

    await expect
      .element(page.getByTestId("connector-outcome"))
      .toMatchTextContent("The last sync failed. Try again, or check the connector settings.");
    await expect.element(page.getByTestId("connector-synced-empty")).not.toBeInTheDocument();
  });
});
