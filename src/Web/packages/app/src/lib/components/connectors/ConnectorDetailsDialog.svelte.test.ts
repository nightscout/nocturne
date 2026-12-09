import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, vi, beforeEach } from "vitest";
import { error } from "@sveltejs/kit";
import { page as pageState } from "$app/state";
import {
  ApiException,
  ConnectorWriteBackPause,
  HistoryReachUnit,
  type SyncResult,
} from "@nocturne/api-client";
import { SyncRequestSchema } from "@nocturne/api-client/schemas";

let syncImpl: () => Promise<SyncResult>;
let sentRequest: unknown;

vi.mock("#lib/api/generated/services.generated.remote.js", () => ({
  triggerConnectorSync: (payload: { request: unknown }) => {
    sentRequest = payload.request;
    return syncImpl();
  },
}));

// The dialog uses Tooltip.Root, whose provider the app layout supplies; the wrapper stands in for it.
import ConnectorDetailsDialog from "./connector-details-dialog-test-wrapper.svelte";

const FALLBACK = "We could not start the sync. Try again.";

async function syncing(
  impl: () => Promise<SyncResult>,
  onSyncComplete?: () => Promise<void>
) {
  syncImpl = impl;

  render(ConnectorDetailsDialog, {
    props: {
      open: true,
      onSyncComplete,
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

  await page.getByRole("button", { name: "Sync a date range" }).click();
}

const syncReturning = (result: SyncResult) => syncing(async () => result);

describe("ConnectorDetailsDialog", () => {
  beforeEach(() => {
    sentRequest = undefined;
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

  it("reports the count a failed sync still landed", async () => {
    await syncReturning({
      success: false,
      message: "Failed to sync Notes: the source refused the request",
      errors: ["Failed to sync Notes: the source refused the request"],
      itemsSynced: { Glucose: 288, Boluses: 12 },
    });

    await expect
      .element(
        page.getByText("Failed to sync Notes: the source refused the request")
      )
      .toBeVisible();
    await expect.element(page.getByText("(300 items)")).toBeVisible();
  });

  it("reports a zero count for a failed sync that landed nothing", async () => {
    await syncReturning({
      success: false,
      message: "Sync failed while fetching data",
      errors: ["Failed to fetch Glucose"],
      itemsSynced: { Glucose: 0 },
    });

    await expect.element(page.getByText("(0 items)")).toBeVisible();
  });

  it("reports the count a successful sync landed", async () => {
    await syncReturning({
      success: true,
      message: "",
      errors: [],
      itemsSynced: { Glucose: 288 },
    });

    await expect.element(page.getByText("(288 items)")).toBeVisible();
  });

  // A re-sync of records the user deleted fetches them and writes none. Showing only the
  // fetched count would present that as a clean success.
  it("says how many records were skipped because the user had deleted them", async () => {
    await syncReturning({
      success: true,
      message: "",
      errors: [],
      itemsSynced: { Glucose: 4210 },
      itemsSkipped: 412,
    });

    await expect
      .element(page.getByText(/412 records were not added again/))
      .toBeVisible();
  });

  // A refused record was answered but not stored; without the count the sync reads as clean.
  it("says how many records could not be stored and where they are kept", async () => {
    await syncReturning({
      success: true,
      message: "",
      errors: [],
      itemsSynced: { Boluses: 40 },
      itemsRefused: 2,
    });

    await expect
      .element(page.getByText(/2 records could not be stored/))
      .toBeVisible();
    await expect
      .element(page.getByRole("link", { name: "Rejected uploads" }))
      .toBeVisible();
  });

  it("mentions no skipped records when nothing was skipped", async () => {
    await syncReturning({
      success: true,
      message: "",
      errors: [],
      itemsSynced: { Glucose: 288 },
      itemsSkipped: 0,
    });

    await expect.element(page.getByText("(288 items)")).toBeVisible();
    await expect
      .element(page.getByText(/because you had deleted/))
      .not.toBeInTheDocument();
  });

  it("shows the server's reason when the sync was refused", async () => {
    await syncing(async () =>
      error(409, "A sync for this connector is already running.")
    );

    await expect
      .element(page.getByText("A sync for this connector is already running."))
      .toBeInTheDocument();
  });

  it("keeps a server fault behind the dialog's own wording", async () => {
    await syncing(async () => error(500, "npgsql: connection reset"));

    await expect.element(page.getByText(FALLBACK)).toBeInTheDocument();
    expect(page.getByText("npgsql: connection reset").elements()).toHaveLength(
      0
    );
  });

  /**
   * The generated client's own rejection is an `Error`, so rendering a caught
   * `message` reads as safe and is not: it is boilerplate the client wrote, and
   * a body it could not parse arrives as a `SyntaxError` quoting the body.
   */
  it("keeps the generated client's own error text out of the panel", async () => {
    await syncing(async () => {
      throw new ApiException(
        "An unexpected server error occurred.",
        500,
        "<html><body>502 Bad Gateway</body></html>",
        {},
        null
      );
    });

    await expect.element(page.getByText(FALLBACK)).toBeInTheDocument();
    expect(
      page.getByText("An unexpected server error occurred.").elements()
    ).toHaveLength(0);
    expect(
      page.getByText("502 Bad Gateway", { exact: false }).elements()
    ).toHaveLength(0);
  });

  it("keeps an unparsable response body out of the panel", async () => {
    await syncing(async () => {
      JSON.parse("<html><body>502 Bad Gateway</body></html>");
      throw new Error("unreachable");
    });

    await expect.element(page.getByText(FALLBACK)).toBeInTheDocument();
    expect(
      page.getByText("502 Bad Gateway", { exact: false }).elements()
    ).toHaveLength(0);
  });

  /** The command validates its payload against this schema before it syncs. */
  it("sends a range the command's schema accepts", async () => {
    await syncReturning({
      success: true,
      message: "",
      errors: [],
      itemsSynced: { Glucose: 1 },
    });

    const parsed = SyncRequestSchema.safeParse(sentRequest);

    expect(parsed.error?.issues ?? []).toEqual([]);
    expect(sentRequest).toMatchObject({
      from: expect.stringMatching(/^\d{4}-\d{2}-\d{2}T/),
      to: expect.stringMatching(/^\d{4}-\d{2}-\d{2}T/),
    });
  });

  it("keeps a refresh the caller could not finish out of the sync's result", async () => {
    const logged: unknown[] = [];
    vi.spyOn(console, "error").mockImplementation((...args) =>
      logged.push(args.join(" "))
    );

    let calls = 0;
    await syncing(
      async () => ({
        success: true,
        message: "",
        errors: [],
        itemsSynced: { Glucose: 288 },
      }),
      async () => {
        calls += 1;
        throw error(500, "npgsql: connection reset");
      }
    );

    await expect
      .element(page.getByText("Sync initiated successfully"))
      .toBeInTheDocument();
    await expect.element(page.getByText("(288 items)")).toBeVisible();
    expect(page.getByText(FALLBACK).elements()).toHaveLength(0);
    expect(calls).toBe(1);
    expect(logged.join(" ")).toContain(
      "Failed to refresh after a connector sync"
    );

    vi.restoreAllMocks();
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

  describe("a paused write-back", () => {
    function renderPaused(
      writeBackPause: ConnectorWriteBackPause | undefined,
      health: { state: string; isHealthy: boolean } = {
        state: "Running",
        isHealthy: true,
      }
    ) {
      render(ConnectorDetailsDialog, {
        props: {
          open: true,
          selectedConnector: {
            id: "nightscout",
            name: "Nightscout",
            status: health.state,
            state: health.state,
            isHealthy: health.isHealthy,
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
      renderPaused(ConnectorWriteBackPause.NeedsApiSecret);

      await expect
        .element(page.getByText("Write-back is paused", { exact: true }))
        .toBeVisible();
      await expect
        .element(
          page.getByText("because no API secret is set", { exact: false })
        )
        .toBeVisible();
      await expect
        .element(
          page.getByText("Reading from the source still works.", {
            exact: false,
          })
        )
        .toBeVisible();
      await expect.element(page.getByText("Healthy")).toBeVisible();
    });

    it("does not say reading works when the connector is in error", async () => {
      renderPaused(ConnectorWriteBackPause.NeedsApiSecret, {
        state: "Error",
        isHealthy: false,
      });

      await expect
        .element(page.getByText("Write-back is paused", { exact: true }))
        .toBeVisible();
      expect(
        page
          .getByText("Reading from the source still works.", { exact: false })
          .elements()
      ).toHaveLength(0);
    });

    it("says a wrong secret was refused", async () => {
      renderPaused(ConnectorWriteBackPause.ApiSecretRefused);

      await expect
        .element(
          page.getByText("The source refused the API secret.", {
            exact: false,
          })
        )
        .toBeVisible();
      expect(
        page
          .getByText("because no API secret is set", { exact: false })
          .elements()
      ).toHaveLength(0);
    });

    it("says nothing when write-back is not paused", async () => {
      renderPaused(undefined);

      await expect.element(page.getByText("Healthy")).toBeVisible();
      expect(
        page.getByText("Write-back is paused", { exact: true }).elements()
      ).toHaveLength(0);
    });
  });
});
