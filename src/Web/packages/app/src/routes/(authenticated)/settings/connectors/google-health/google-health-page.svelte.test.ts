import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import {
  GoogleHealthCategoryKind,
  GoogleHealthConnectionState,
  GoogleHealthFound,
  GoogleHealthSyncPhase,
  GoogleHealthTypeState,
  type ConnectorStatusDto,
  type GoogleHealthDataTypeStatus,
  type GoogleHealthStatus,
} from "#lib/api/index.js";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { googleHealthMocks } from "#lib/test-stubs/google-health.js";

import GoogleHealthPage from "./google-health-page.svelte";

vi.mock(
  "#lib/api/generated/googleHealths.generated.remote.js",
  () => import("#lib/test-stubs/google-health.js")
);
vi.mock("#lib/api/generated/connectorStatus.generated.remote.js", () => ({
  getStatus: () =>
    remoteQuery(() => connectorStatuses.value, { refresh: connectorStatuses.refresh }),
  dismissUnread: vi.fn(),
}));
const connectorStatuses = vi.hoisted(() => ({
  value: [] as ConnectorStatusDto[],
  refresh: vi.fn(() => Promise.resolve()),
}));

function type(
  dataType: string,
  overrides: Partial<GoogleHealthDataTypeStatus> = {}
): GoogleHealthDataTypeStatus {
  return {
    dataType,
    state: GoogleHealthTypeState.NotScanned,
    found: GoogleHealthFound.NotScanned,
    count: 0,
    selectable: true,
    ...overrides,
  };
}

function status(
  overrides: Partial<GoogleHealthStatus> = {},
  types: GoogleHealthDataTypeStatus[] = [type("steps"), type("heart-rate")]
): GoogleHealthStatus {
  return {
    available: true,
    connectionState: GoogleHealthConnectionState.Disconnected,
    configured: false,
    connected: false,
    historyDays: 7,
    selectedTypes: ["steps", "heart-rate", "weight", "sleep"],
    previewRequired: false,
    categories: [
      {
        kind: GoogleHealthCategoryKind.Activity,
        hasSelectable: true,
        types: types.filter((entry) => entry.dataType !== "heart-rate"),
      },
      {
        kind: GoogleHealthCategoryKind.Vitals,
        hasSelectable: true,
        types: types.filter((entry) => entry.dataType === "heart-rate"),
      },
    ],
    ...overrides,
  };
}

const connected = (
  overrides: Partial<GoogleHealthStatus> = {},
  types?: GoogleHealthDataTypeStatus[]
) =>
  status(
    {
      configured: true,
      connected: true,
      connectionState: GoogleHealthConnectionState.Active,
      ...overrides,
    },
    types
  );

const scanReturns = (result: GoogleHealthStatus) =>
  googleHealthMocks.preview.mockImplementation(async () => {
    googleHealthMocks.status.mockResolvedValue(result);
    return result;
  });

const refreshInventory = () =>
  page.getByRole("button", { name: "Refresh inventory", exact: true }).click();

describe("Google Health connector page", () => {
  beforeEach(() => {
    vi.resetAllMocks();
    googleHealthMocks.status.mockResolvedValue(status());
    googleHealthMocks.preview.mockResolvedValue(connected());
    connectorStatuses.value = [];
    connectorStatuses.refresh.mockResolvedValue(undefined);
  });

  it("shows what a sync could not read, of this connector alone", async () => {
    connectorStatuses.value = [
      { id: "glooko", unread: { doses: 1 } },
      { id: "googlehealth", unread: { records: 2 } },
    ] as ConnectorStatusDto[];
    await render(GoogleHealthPage);

    await expect.element(page.getByText(/^2 records were not added/)).toBeVisible();
    expect(page.getByText(/dose was not added/).elements()).toHaveLength(0);
  });

  it("deletes imported data after the typed word, and says in the dialog why it could not", async () => {
    googleHealthMocks.status.mockResolvedValue(status({ configured: true }));
    googleHealthMocks.purge.mockRejectedValueOnce(new Error("down"));
    await render(GoogleHealthPage);

    await page.getByRole("button", { name: "Delete imported Google Health data" }).click();
    const dialog = page.getByRole("alertdialog");
    const confirm = dialog.getByRole("button", { name: "Delete imported data" });
    await expect.element(confirm).toBeDisabled();
    await page.getByRole("textbox").fill("DELETE");
    await confirm.click();
    await expect.element(dialog.getByRole("alert")).toBeVisible();

    await confirm.click();
    await expect.element(dialog).not.toBeInTheDocument();
    expect(googleHealthMocks.purge).toHaveBeenCalledTimes(2);
  });

  it.each([
    [["steps"], true],
    [["heart-rate"], true],
    [["weight"], false],
  ])("warns of a second source of %s: %s", async (selectedTypes, warns) => {
    googleHealthMocks.status.mockResolvedValue(connected({ selectedTypes }));
    await render(GoogleHealthPage);
    await expect.element(page.getByRole("checkbox", { name: "Import Steps" })).toBeVisible();
    const warning = page.getByText(/count two times/);
    if (warns) await expect.element(warning).toBeVisible();
    else await expect.element(warning).not.toBeInTheDocument();
  });

  it("loads connection status without automatically scanning inventory", async () => {
    googleHealthMocks.status.mockResolvedValue(connected());
    await render(GoogleHealthPage);
    await expect
      .element(page.getByRole("button", { name: "Disconnect", exact: true }))
      .toBeEnabled();
    await expect
      .poll(() => googleHealthMocks.status.mock.calls.length, { timeout: 10000 })
      .toBeGreaterThan(1);
    expect(googleHealthMocks.preview).not.toHaveBeenCalled();
    await refreshInventory();
    await expect.poll(() => googleHealthMocks.preview.mock.calls.length).toBe(1);
  });

  it("shows disconnect progress during a scan and discards its late failure", async () => {
    googleHealthMocks.status.mockResolvedValue(connected());
    let finishDisconnect!: (value: GoogleHealthStatus) => void;
    let failPreview!: (error: unknown) => void;
    googleHealthMocks.disconnect.mockImplementation(
      () => new Promise((resolve) => (finishDisconnect = resolve))
    );
    googleHealthMocks.preview.mockImplementation(
      () => new Promise((_, reject) => (failPreview = reject))
    );
    await render(GoogleHealthPage);
    await refreshInventory();
    await page.getByRole("button", { name: "Disconnect", exact: true }).click();
    await expect
      .element(page.getByRole("button", { name: "Disconnecting…", exact: true }))
      .toBeDisabled();
    await expect
      .element(page.getByRole("status"))
      .toMatchTextContent("Nocturne is stopping the current scan or import.");
    const disconnected = status({ configured: true });
    googleHealthMocks.status.mockResolvedValue(disconnected);
    finishDisconnect(disconnected);
    failPreview(new Error("cancelled scan"));
    await expect
      .element(page.getByRole("button", { name: "Connect Google Health", exact: true }))
      .toBeEnabled();
    await expect
      .element(page.getByRole("status"))
      .toMatchTextContent("Nocturne kept your imported data.");
    await expect.element(page.getByRole("alert")).not.toBeInTheDocument();
    expect(googleHealthMocks.disconnect).toHaveBeenCalledTimes(1);
  });

  it("shows the server's pending disconnect after remounting without starting another scan", async () => {
    googleHealthMocks.status.mockResolvedValue(status({ configured: true, isDisconnecting: true }));
    await render(GoogleHealthPage);
    await expect
      .element(page.getByRole("status"))
      .toMatchTextContent("Disconnecting Google Health");
    await expect
      .element(page.getByRole("button", { name: "Connect Google Health", exact: true }))
      .toBeDisabled();
    expect(googleHealthMocks.preview).not.toHaveBeenCalled();
    expect(googleHealthMocks.disconnect).not.toHaveBeenCalled();
  });

  it.each(["Sync now", "Save selection and import"])(
    "treats %s scheduling conflicts as coordination and polls completion",
    async (action) => {
      googleHealthMocks.status.mockResolvedValue(connected({ selectedTypes: ["steps"] }));
      googleHealthMocks.sync.mockRejectedValue({
        status: 400,
        body: { message: "already_running" },
      });
      await render(GoogleHealthPage);
      const button = page.getByRole("button", { name: action, exact: true });
      await expect.element(button).toBeEnabled();
      googleHealthMocks.status.mockResolvedValue(
        connected({
          selectedTypes: ["steps"],
          isSyncing: true,
          syncPhase: GoogleHealthSyncPhase.Preparing,
        })
      );
      await button.click();
      await expect
        .element(
          page.getByText(
            "The import is running in the background. You can leave this page and return later.",
            { exact: true }
          )
        )
        .toBeVisible();
      await expect.element(page.getByRole("alert")).not.toBeInTheDocument();
      await expect.element(button).toBeDisabled();
      expect(googleHealthMocks.sync).toHaveBeenCalledTimes(1);
      googleHealthMocks.status.mockResolvedValue(connected({ selectedTypes: ["steps"] }));
      await expect
        .element(page.getByText("Google Health import completed.", { exact: true }))
        .toBeVisible();
      await expect.element(button).toBeEnabled();
    }
  );

  it("keeps a Sync now conflict recoverable when its immediate status refresh fails", async () => {
    googleHealthMocks.status.mockResolvedValue(connected({ selectedTypes: ["steps"] }));
    googleHealthMocks.sync.mockRejectedValue({
      status: 400,
      body: { message: "already_running" },
    });
    await render(GoogleHealthPage);
    const button = page.getByRole("button", { name: "Sync now", exact: true });
    await expect.element(button).toBeEnabled();
    googleHealthMocks.status.mockRejectedValueOnce(new Error("temporary status failure"));
    await button.click();
    const unavailable = page.getByText("Import status is temporarily unavailable. Retrying.", {
      exact: true,
    });
    await expect.element(unavailable).toBeVisible();
    await expect.element(page.getByRole("alert")).not.toBeInTheDocument();
    googleHealthMocks.status.mockResolvedValue(
      connected({
        selectedTypes: ["steps"],
        isSyncing: true,
        syncPhase: GoogleHealthSyncPhase.Preparing,
      })
    );
    await expect.element(page.getByRole("progressbar")).toBeVisible();
    await expect.element(unavailable).not.toBeInTheDocument();
  });

  it("polls progress and completion without a websocket event", async () => {
    googleHealthMocks.status.mockResolvedValue(
      connected({
        importFrom: "2026-08-01T00:00:00Z",
        isSyncing: true,
        syncPhase: GoogleHealthSyncPhase.Preparing,
      })
    );
    await render(GoogleHealthPage);
    await expect.element(page.getByText("Preparing the import")).toBeVisible();
    googleHealthMocks.status.mockResolvedValue(
      connected({
        isSyncing: true,
        syncPhase: GoogleHealthSyncPhase.Reading,
        syncDataType: "steps",
        syncProgressPercent: 22,
        syncPagesRead: 12,
        importFrom: "2026-08-01T00:00:00Z",
      })
    );
    await expect
      .element(page.getByRole("progressbar", { name: "Google Health import progress" }))
      .toHaveAttribute("aria-valuenow", "22");
    await expect.element(page.getByText("Reading Steps")).toBeVisible();
    await expect.element(page.getByText("12 Google pages read for this data type")).toBeVisible();
    const unreadReads = connectorStatuses.refresh.mock.calls.length;
    googleHealthMocks.status.mockResolvedValue(
      connected({
        importFrom: undefined,
        backfillComplete: true,
        backfillSyncedThrough: "2026-08-01T00:00:00Z",
        historyDays: 30,
      })
    );
    await expect
      .element(page.getByText("Google Health import completed.", { exact: true }))
      .toBeVisible();
    expect(connectorStatuses.refresh.mock.calls.length).toBe(unreadReads + 1);
    await expect.element(page.getByRole("progressbar")).not.toBeInTheDocument();
    await expect.element(page.getByLabelText("Import data from")).toHaveValue("");
    await expect
      .element(page.getByText("Synchronized back through 2026-08-01.", { exact: false }))
      .toMatchTextContent("Imported history is kept.");
    await expect
      .element(page.getByText("a new import covers the last 30 days", { exact: false }))
      .toBeVisible();
    await expect.element(page.getByText("last 7 days", { exact: false })).not.toBeInTheDocument();
    await page.getByRole("button", { name: "Save import settings" }).click();
    await expect.poll(() => googleHealthMocks.save.mock.calls.length).toBe(1);
    expect(googleHealthMocks.save).toHaveBeenCalledWith(
      expect.objectContaining({ importFrom: null })
    );
  });

  it("preserves an unsaved import date when polling completes a sync", async () => {
    googleHealthMocks.status.mockResolvedValue(connected({ importFrom: "2026-08-01T00:00:00Z" }));
    googleHealthMocks.sync.mockResolvedValue(
      connected({ importFrom: "2026-08-01T00:00:00Z", isSyncing: true })
    );
    await render(GoogleHealthPage);

    const importFrom = page.getByLabelText("Import data from");
    await expect.element(importFrom).toHaveValue("2026-08-01");
    await importFrom.fill("2026-09-01");
    await page.getByRole("button", { name: "Sync now" }).click();

    googleHealthMocks.status.mockResolvedValue(
      connected({ importFrom: undefined, backfillComplete: true })
    );
    await expect
      .element(page.getByText("Google Health import completed.", { exact: true }))
      .toBeVisible();
    await expect.element(importFrom).toHaveValue("2026-09-01");
  });

  it("keeps category expansion choices while status polling refreshes", async () => {
    googleHealthMocks.status.mockResolvedValue(connected());
    await render(GoogleHealthPage);

    const vitals = page.getByTestId("google-health-category-vitals");
    await expect.element(vitals).toHaveAttribute("open");
    await page.getByText("Vitals", { exact: true }).click();
    await expect.element(vitals).not.toHaveAttribute("open");

    const statusCalls = googleHealthMocks.status.mock.calls.length;
    googleHealthMocks.status.mockResolvedValue(
      connected({
        isSyncing: true,
        syncPhase: GoogleHealthSyncPhase.Reading,
        syncProgressPercent: 22,
      })
    );
    await expect
      .poll(() => googleHealthMocks.status.mock.calls.length, { timeout: 10000 })
      .toBeGreaterThan(statusCalls);
    await expect
      .element(page.getByRole("progressbar", { name: "Google Health import progress" }))
      .toHaveAttribute("aria-valuenow", "22");
    await expect.element(vitals).not.toHaveAttribute("open");
  });

  it("connects with one click, saving the default selection and seven-day history", async () => {
    googleHealthMocks.start.mockResolvedValue({ url: "" });
    await render(GoogleHealthPage);
    await page.getByRole("button", { name: "Connect Google Health", exact: true }).click();
    await expect.poll(() => googleHealthMocks.start.mock.calls.length).toBe(1);
    expect(googleHealthMocks.save).toHaveBeenCalledWith({
      dataTypes: ["steps", "heart-rate", "weight", "sleep", "nutrition-log", "hydration-log"],
      historyDays: 7,
      importFrom: null,
      previewOnly: true,
      nutritionAsCarbs: false,
      nutritionToLoops: false,
    });
  });

  it("saves meals counted as carbs only when the person turns it on", async () => {
    googleHealthMocks.status.mockResolvedValue(connected({ selectedTypes: ["nutrition-log"] }));
    await render(GoogleHealthPage);
    const toggle = page.getByRole("switch", { name: "Count meals as carbs" });
    await expect.element(toggle).toBeEnabled();
    await expect.element(toggle).not.toBeChecked();
    await toggle.click();
    await page.getByRole("button", { name: "Save selection and import", exact: true }).click();
    await expect.poll(() => googleHealthMocks.save.mock.calls.length).toBe(1);
    expect(googleHealthMocks.save).toHaveBeenCalledWith(
      expect.objectContaining({ dataTypes: ["nutrition-log"], nutritionAsCarbs: true })
    );
  });

  it("offers sending meals to the loop only with meals counted as carbs, and saves it off by default", async () => {
    googleHealthMocks.status.mockResolvedValue(connected({ selectedTypes: ["nutrition-log"] }));
    await render(GoogleHealthPage);
    const loops = page.getByRole("switch", { name: "Send Google Health meals to my loop" });
    await expect.element(page.getByRole("switch", { name: "Count meals as carbs" })).toBeEnabled();
    await expect.element(loops).not.toBeInTheDocument();

    await page.getByRole("switch", { name: "Count meals as carbs" }).click();
    await expect.element(loops).not.toBeChecked();
    await expect.element(page.getByText(/the loop can count that meal/)).toBeVisible();
    await page.getByRole("button", { name: "Save selection and import", exact: true }).click();
    await expect.poll(() => googleHealthMocks.save.mock.calls.length).toBe(1);
    expect(googleHealthMocks.save).toHaveBeenLastCalledWith(
      expect.objectContaining({ nutritionAsCarbs: true, nutritionToLoops: false })
    );
  });

  it("saves meals sent to the loop only when the person turns it on", async () => {
    googleHealthMocks.status.mockResolvedValue(
      connected({ selectedTypes: ["nutrition-log"], nutritionAsCarbs: true })
    );
    await render(GoogleHealthPage);
    await page.getByRole("switch", { name: "Send Google Health meals to my loop" }).click();
    await page.getByRole("button", { name: "Save selection and import", exact: true }).click();
    await expect.poll(() => googleHealthMocks.save.mock.calls.length).toBe(1);
    expect(googleHealthMocks.save).toHaveBeenCalledWith(
      expect.objectContaining({ nutritionAsCarbs: true, nutritionToLoops: true })
    );
  });

  it("shows the saved choice to send meals to the loop", async () => {
    googleHealthMocks.status.mockResolvedValue(
      connected({
        selectedTypes: ["nutrition-log"],
        nutritionAsCarbs: true,
        nutritionToLoops: true,
      })
    );
    await render(GoogleHealthPage);
    await expect
      .element(page.getByRole("switch", { name: "Send Google Health meals to my loop" }))
      .toBeChecked();
  });

  it("offers meals counted as carbs only while meals are selected", async () => {
    googleHealthMocks.status.mockResolvedValue(connected({ selectedTypes: ["steps"] }));
    await render(GoogleHealthPage);
    await expect
      .element(page.getByRole("button", { name: "Save selection and import", exact: true }))
      .toBeEnabled();
    await expect
      .element(page.getByRole("switch", { name: "Count meals as carbs" }))
      .not.toBeInTheDocument();
  });

  it("reconnects a saved connection without overwriting its settings", async () => {
    googleHealthMocks.status.mockResolvedValue(status({ configured: true }));
    googleHealthMocks.start.mockResolvedValue({ url: "" });
    await render(GoogleHealthPage);

    await page.getByRole("button", { name: "Connect Google Health", exact: true }).click();

    await expect.poll(() => googleHealthMocks.start.mock.calls.length).toBe(1);
    expect(googleHealthMocks.save).not.toHaveBeenCalled();
  });

  it("offers access the person declined at sign-in without a disconnect", async () => {
    googleHealthMocks.status.mockResolvedValue(connected({ accessDeclined: true }));
    googleHealthMocks.start.mockResolvedValue({ url: "" });
    await render(GoogleHealthPage);

    await expect
      .element(page.getByText(/You did not give Nocturne access to some data/))
      .toBeVisible();
    await page.getByRole("button", { name: "Give access to more data", exact: true }).click();

    await expect.poll(() => googleHealthMocks.start.mock.calls.length).toBe(1);
    expect(googleHealthMocks.save).not.toHaveBeenCalled();
    expect(googleHealthMocks.disconnect).not.toHaveBeenCalled();
  });

  it("explains that the operator has not enabled Google Health", async () => {
    googleHealthMocks.status.mockResolvedValue(
      status({ available: false, connectionState: GoogleHealthConnectionState.Unavailable })
    );
    await render(GoogleHealthPage);
    await expect
      .element(
        page.getByText("Your Nocturne operator did not enable Google Health on this server.")
      )
      .toBeVisible();
    await expect
      .element(page.getByRole("link", { name: "How Google Health is enabled" }))
      .toHaveAttribute(
        "href",
        "https://getnocturne.dev/docs/data-sources/google-health?utm_source=nocturne-app&utm_medium=app&utm_content=google-health-unavailable"
      );
    await expect
      .element(page.getByRole("button", { name: "Connect Google Health" }))
      .not.toBeInTheDocument();
    await expect.element(page.getByText("Unavailable", { exact: true })).toBeVisible();
  });

  it("pauses imports for a connected tenant once the operator turns Google Health off", async () => {
    googleHealthMocks.status.mockResolvedValue(
      connected({
        available: false,
        connectionState: GoogleHealthConnectionState.Unavailable,
        selectedTypes: ["steps"],
      })
    );
    await render(GoogleHealthPage);
    await expect
      .element(
        page.getByText("imports are paused because your Nocturne operator", { exact: false })
      )
      .toBeVisible();
    await expect.element(page.getByText("Unavailable", { exact: true })).toBeVisible();
    for (const name of ["Sync now", "Save selection and import", "Refresh inventory"])
      await expect.element(page.getByRole("button", { name, exact: true })).toBeDisabled();
    await expect
      .element(page.getByRole("button", { name: "Disconnect", exact: true }))
      .toBeEnabled();
  });

  it("renders the backend's per-type state with frontend labels", async () => {
    googleHealthMocks.status.mockResolvedValue(
      connected({}, [
        type("steps", {
          state: GoogleHealthTypeState.Importing,
          found: GoogleHealthFound.Found,
          count: 42,
          destination: "step-counts",
        }),
        type("heart-rate", {
          state: GoogleHealthTypeState.ReadFailed,
          found: GoogleHealthFound.ScanFailed,
          errorCode: "google_unavailable",
          selectable: false,
        }),
        type("menstrual-period", {
          state: GoogleHealthTypeState.NoReadonlyScope,
          selectable: false,
        }),
      ])
    );
    await render(GoogleHealthPage);

    const steps = page.getByRole("row", { name: /Steps/ });
    await expect.element(steps).toMatchTextContent("Yes (42)");
    await expect.element(steps).toMatchTextContent("Step history");
    await expect.element(steps).toMatchTextContent("Import enabled");
    const heart = page.getByRole("row", { name: /Heart rate/ });
    await expect.element(heart).toMatchTextContent("Scan failed");
    await expect.element(heart).toMatchTextContent("Read failed (google_unavailable)");
    await expect
      .element(page.getByRole("row", { name: /Menstrual period/ }))
      .toMatchTextContent("Google Health currently provides no read-only scope for this type.");
    await expect
      .element(page.getByRole("checkbox", { name: "Import Menstrual period" }))
      .toBeDisabled();
  });

  it("shows the scanned inventory the preview returns", async () => {
    googleHealthMocks.status.mockResolvedValue(connected());
    scanReturns(
      connected({}, [
        type("steps"),
        type("heart-rate", {
          state: GoogleHealthTypeState.Available,
          found: GoogleHealthFound.Found,
          count: 7,
        }),
      ])
    );
    await render(GoogleHealthPage);
    await refreshInventory();
    await expect
      .element(page.getByRole("row", { name: /Heart rate/ }))
      .toMatchTextContent("Yes (7)");
  });

  it.each(["already_running", "google_unavailable"])(
    "clears stale inventory feedback after retrying %s",
    async (errorCode) => {
      googleHealthMocks.status.mockResolvedValue(connected());
      googleHealthMocks.preview.mockRejectedValueOnce({
        status: errorCode === "already_running" ? 400 : 502,
        body: { message: errorCode },
      });
      scanReturns(
        connected({}, [
          type("steps"),
          type("heart-rate", { found: GoogleHealthFound.Found, count: 42 }),
        ])
      );
      await render(GoogleHealthPage);
      await refreshInventory();
      const feedback = page.getByRole(errorCode === "already_running" ? "status" : "alert");
      await expect.element(feedback).toBeVisible();
      await refreshInventory();
      await expect.element(page.getByRole("row", { name: /Heart rate/ })).toMatchTextContent("42");
      await expect.element(feedback).not.toBeInTheDocument();
    }
  );

  it("allows an unselectable selected type to be unchecked and saved without syncing", async () => {
    googleHealthMocks.status.mockResolvedValue(
      connected({ selectedTypes: ["steps", "heart-rate"] }, [
        type("steps"),
        type("heart-rate", { state: GoogleHealthTypeState.ReadFailed, selectable: false }),
      ])
    );
    await render(GoogleHealthPage);
    await page.getByRole("checkbox", { name: "Import Heart rate" }).click();
    await page.getByRole("button", { name: "Save import settings", exact: true }).click();
    await expect.poll(() => googleHealthMocks.save.mock.calls.length).toBe(1);
    expect(googleHealthMocks.save).toHaveBeenCalledWith(
      expect.objectContaining({ dataTypes: ["steps"] })
    );
    expect(googleHealthMocks.sync).not.toHaveBeenCalled();
  });

  it("saves an older history date and an empty selection without reconnecting", async () => {
    googleHealthMocks.status
      .mockResolvedValueOnce(
        connected({ selectedTypes: ["heart-rate"], importFrom: "2026-08-29T00:00:00Z" })
      )
      .mockResolvedValue(
        connected({
          selectedTypes: [],
          importFrom: "2020-01-01T00:00:00Z",
          connectionState: GoogleHealthConnectionState.NothingSelected,
        })
      );
    await render(GoogleHealthPage);
    await page.getByRole("checkbox", { name: "Import Heart rate" }).click();
    await page.getByLabelText("Import data from").fill("2020-01-01");
    await page.getByRole("button", { name: "Save import settings", exact: true }).click();
    await expect.poll(() => googleHealthMocks.save.mock.calls.length).toBe(1);
    expect(googleHealthMocks.save).toHaveBeenCalledWith(
      expect.objectContaining({ dataTypes: [], importFrom: "2020-01-01T00:00:00.000Z" })
    );
    expect(googleHealthMocks.sync).not.toHaveBeenCalled();
    expect(googleHealthMocks.start).not.toHaveBeenCalled();
    await expect
      .element(
        page.getByText(
          "Google Health is connected. Imports are paused because no data types are selected."
        )
      )
      .toBeVisible();
    await expect
      .element(page.getByRole("button", { name: "Sync now", exact: true }))
      .toBeDisabled();
  });

  it("asks for review before importing", async () => {
    googleHealthMocks.status.mockResolvedValue(
      connected({
        previewRequired: true,
        connectionState: GoogleHealthConnectionState.ReviewRequired,
      })
    );
    await render(GoogleHealthPage);
    await expect
      .element(page.getByText("Review the available data below", { exact: false }))
      .toBeVisible();
    await expect.element(page.getByRole("button", { name: "Sync now" })).toBeDisabled();
    await expect
      .element(page.getByRole("button", { name: "Save selection and import" }))
      .toBeEnabled();
  });

  describe("confirming the selection", () => {
    const review = () =>
      connected({
        previewRequired: true,
        connectionState: GoogleHealthConnectionState.ReviewRequired,
      });
    const guidance = () =>
      page.getByText("Google access is authorized, but nothing is imported", {
        exact: false,
      });

    it("keeps the next-step guidance beside the selection until the server confirms it", async () => {
      googleHealthMocks.status.mockResolvedValue(review());
      await render(GoogleHealthPage);
      await expect.element(guidance()).toBeVisible();
      googleHealthMocks.status.mockResolvedValue(connected());
      await expect.element(guidance()).not.toBeInTheDocument();
    });

    it("saves without importing and says no import has started", async () => {
      googleHealthMocks.status.mockResolvedValue(review());
      await render(GoogleHealthPage);
      await expect.element(guidance()).toBeVisible();
      googleHealthMocks.status.mockResolvedValue(connected());
      await page.getByRole("button", { name: "Save import settings", exact: true }).click();
      await expect.poll(() => googleHealthMocks.save.mock.calls.length).toBe(1);
      expect(googleHealthMocks.save).toHaveBeenCalledWith(
        expect.objectContaining({ previewOnly: false })
      );
      expect(googleHealthMocks.sync).not.toHaveBeenCalled();
      await expect
        .element(page.getByText("No import has started.", { exact: false }))
        .toBeVisible();
      await expect
        .element(page.getByText("The import is running in the background", { exact: false }))
        .not.toBeInTheDocument();
    });

    it("saves and requests an import, reporting the running import", async () => {
      googleHealthMocks.status.mockResolvedValue(review());
      googleHealthMocks.sync.mockResolvedValue(
        connected({ isSyncing: true, syncPhase: GoogleHealthSyncPhase.Preparing })
      );
      await render(GoogleHealthPage);
      await page.getByRole("button", { name: "Save selection and import", exact: true }).click();
      await expect.poll(() => googleHealthMocks.sync.mock.calls.length).toBe(1);
      expect(googleHealthMocks.save).toHaveBeenCalledWith(
        expect.objectContaining({ previewOnly: false })
      );
      await expect
        .element(page.getByText("The import is running in the background", { exact: false }))
        .toBeVisible();
      await expect
        .element(page.getByText("No import has started.", { exact: false }))
        .not.toBeInTheDocument();
    });

    it("does not promise automatic sync while the operator has turned Google Health off", async () => {
      googleHealthMocks.status.mockResolvedValue(
        connected({
          available: false,
          connectionState: GoogleHealthConnectionState.Unavailable,
          selectedTypes: ["steps"],
        })
      );
      await render(GoogleHealthPage);
      await page.getByRole("button", { name: "Save import settings", exact: true }).click();
      await expect.poll(() => googleHealthMocks.save.mock.calls.length).toBe(1);
      expect(googleHealthMocks.sync).not.toHaveBeenCalled();
      await expect
        .element(
          page.getByText("Imports resume when your Nocturne operator", { exact: false }).first()
        )
        .toBeVisible();
      await expect
        .element(page.getByText("Automatic sync picks up", { exact: false }))
        .not.toBeInTheDocument();
      await expect
        .element(page.getByText("Automatic sync imports it", { exact: false }))
        .not.toBeInTheDocument();
    });

    it("states only what was saved when a scheduled import is already running", async () => {
      googleHealthMocks.status.mockResolvedValue(connected({ selectedTypes: ["steps"] }));
      await render(GoogleHealthPage);
      const button = page.getByRole("button", { name: "Save import settings", exact: true });
      await expect.element(button).toBeEnabled();
      googleHealthMocks.status.mockResolvedValue(
        connected({
          selectedTypes: ["steps"],
          isSyncing: true,
          syncPhase: GoogleHealthSyncPhase.Preparing,
        })
      );
      await button.click();
      await expect.poll(() => googleHealthMocks.save.mock.calls.length).toBe(1);
      await expect.element(page.getByText("Import settings saved.", { exact: true })).toBeVisible();
      await expect
        .element(page.getByText("No import has started.", { exact: false }))
        .not.toBeInTheDocument();
    });

    it("confirms an empty selection as paused without importing", async () => {
      googleHealthMocks.status.mockResolvedValue(connected({ selectedTypes: ["steps"] }));
      await render(GoogleHealthPage);
      await page.getByRole("checkbox", { name: "Import Steps" }).click();
      googleHealthMocks.status.mockResolvedValue(
        connected({
          selectedTypes: [],
          connectionState: GoogleHealthConnectionState.NothingSelected,
        })
      );
      await page.getByRole("button", { name: "Save import settings", exact: true }).click();
      await expect.poll(() => googleHealthMocks.save.mock.calls.length).toBe(1);
      expect(googleHealthMocks.save).toHaveBeenCalledWith(
        expect.objectContaining({ dataTypes: [] })
      );
      expect(googleHealthMocks.sync).not.toHaveBeenCalled();
      await expect
        .element(page.getByText("Import settings saved. Imports are paused", { exact: false }))
        .toBeVisible();
    });
  });

  it("shows persisted historical progress after reloading", async () => {
    googleHealthMocks.status.mockResolvedValue(
      connected({ backfillSyncedThrough: "2025-06-01T00:00:00.000Z", backfillComplete: false })
    );
    await render(GoogleHealthPage);
    await expect
      .element(page.getByText("Historical import progress", { exact: true }))
      .toBeVisible();
    await expect
      .element(page.getByText("Synchronized back through 2025-06-01.", { exact: false }))
      .toBeVisible();
  });

  it("links the shared connector reset page from the connection", async () => {
    googleHealthMocks.status.mockResolvedValue(connected());
    await render(GoogleHealthPage);
    await expect.element(page.getByText("Import recovery", { exact: true })).toBeVisible();
    await expect
      .element(page.getByRole("link", { name: "Open connector reset" }))
      .toHaveAttribute("href", "/settings/admin/connector-cursors");
  });

  it("asks for review rather than promising automatic sync when an error is also reported", async () => {
    googleHealthMocks.status.mockResolvedValue(
      connected({
        previewRequired: true,
        errorCode: "partial_consent",
        connectionState: GoogleHealthConnectionState.ReviewRequired,
      })
    );
    await render(GoogleHealthPage);
    await expect
      .element(page.getByText("Review the available data below", { exact: false }))
      .toBeVisible();
    await expect
      .element(page.getByText("Not every requested permission was granted.", { exact: true }))
      .toBeVisible();
    await expect
      .element(page.getByText("Automatic sync runs on a schedule", { exact: false }))
      .not.toBeInTheDocument();
  });

  it("shows a running import as paused once the operator turns Google Health off", async () => {
    googleHealthMocks.status.mockResolvedValue(
      connected({
        available: false,
        isSyncing: true,
        syncPhase: GoogleHealthSyncPhase.Reading,
        connectionState: GoogleHealthConnectionState.Unavailable,
      })
    );
    await render(GoogleHealthPage);
    await expect.element(page.getByText("Unavailable", { exact: true })).toBeVisible();
    await expect
      .element(
        page.getByText("imports are paused because your Nocturne operator", { exact: false })
      )
      .toBeVisible();
  });

  it("explains a session the server's new Google client cannot use", async () => {
    googleHealthMocks.status.mockResolvedValue(
      status({ configured: true, errorCode: "client_changed" })
    );
    await render(GoogleHealthPage);
    await expect
      .element(page.getByText("This server's Google client has changed", { exact: false }))
      .toBeVisible();
    await expect
      .element(page.getByRole("button", { name: "Connect Google Health", exact: true }))
      .toBeEnabled();
  });

  describe("after the sign-in redirect", () => {
    const path = location.pathname;
    afterEach(() => history.replaceState(null, "", path));

    it("explains the specific reason the callback carried", async () => {
      history.replaceState(null, "", `${path}?connection=account_mismatch`);
      await render(GoogleHealthPage);
      await expect
        .element(page.getByRole("alert"))
        .toMatchTextContent(
          "This is a different Google account. Purge the old import before switching."
        );
    });

    it("ignores a value it has no sentence for", async () => {
      history.replaceState(null, "", `${path}?connection=%3Cb%3Eforged%3C%2Fb%3E`);
      await render(GoogleHealthPage);
      await expect
        .element(page.getByRole("button", { name: "Connect Google Health", exact: true }))
        .toBeEnabled();
      await expect.element(page.getByRole("alert")).not.toBeInTheDocument();
    });
  });
});
