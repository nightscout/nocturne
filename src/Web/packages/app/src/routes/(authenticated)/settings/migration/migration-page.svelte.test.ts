import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, vi, beforeEach, afterEach } from "vitest";
import {
  CompatibilityBand,
  ConnectorWriteBackPause,
  DisconnectBlocker,
  MigrationJobState,
  MigrationMode,
  MigrationPhase,
  type NightscoutTransitionStatus,
} from "#lib/api/index.js";
import type { MigrationJobInfo } from "#lib/api/index.js";

let history: MigrationJobInfo[] = [];
/** What a status poll answers; the history it leaves behind stands in for the server's. */
let polled: { status: object; history: MigrationJobInfo[] } | null = null;

const remote = vi.hoisted(() => ({
  historyCalls: 0,
  statusCalls: 0,
  statusError: undefined as Error | undefined,
  historyGate: undefined as Promise<void> | undefined,
  status: {} as Record<string, unknown>,
  startResult: undefined as { id: string } | undefined,
  enhanceCallback: undefined as
    | undefined
    | ((args: { submit: () => Promise<void> }) => Promise<void>),
  onCancel: undefined as undefined | (() => void),
  pending: { hasPendingConfig: false } as Record<string, unknown>,
}));

// The factory is hoisted above every declaration in this file, so anything it evaluates eagerly
// has to be built inside it; only the lazy `history` read may reach out.
vi.mock("#lib/api/generated/migrations.generated.remote.js", async () => {
  const { remoteCommand, remoteFormFields } = await import("#lib/test-stubs/remote-resource.js");
  const inertForm = {
    enhance: () => ({}),
    pending: 0,
    result: undefined,
    fields: remoteFormFields(),
  };

  return {
    getPendingConfig: () => createQueryResource(() => Promise.resolve(remote.pending)),
    getSources: () => createQueryResource(() => Promise.resolve([])),
    getHistory: () =>
      createQueryResource(() => {
        remote.historyCalls += 1;
        return remote.historyGate
          ? remote.historyGate.then(() => history)
          : Promise.resolve(history);
      }),
    getStatus: () =>
      createQueryResource(() => {
        remote.statusCalls += 1;
        if (remote.statusError) return Promise.reject(remote.statusError);
        if (!polled) return Promise.resolve(remote.status);
        history = polled.history;
        return Promise.resolve(polled.status);
      }),
    testConnection: inertForm,
    startMigration: {
      fields: remoteFormFields(),
      pending: 0,
      get result() {
        return remote.startResult;
      },
      enhance: (callback: typeof remote.enhanceCallback) => {
        remote.enhanceCallback = callback;
        return {};
      },
    },
    cancelMigration: remoteCommand(() => {
      remote.onCancel?.();
    }),
  };
});

const transition = vi.hoisted(() => ({
  status: undefined as object | undefined,
}));

vi.mock("#lib/api/generated/nightscoutTransitions.generated.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return { getTransitionStatus: () => remoteQuery(() => transition.status) };
});

import MigrationPage from "./+page.svelte";
import { createQueryResource } from "#lib/test-stubs/remote-resource.js";

const entry = (overrides: Partial<MigrationJobInfo>): MigrationJobInfo =>
  ({
    id: "11111111-1111-1111-1111-111111111111",
    mode: MigrationMode.Api,
    createdAt: "2026-09-01T00:00:00Z",
    sourceDescription: "mynightscout.example",
    state: MigrationJobState.Completed,
    startedAt: "2026-09-01T00:00:00Z",
    completedAt: "2026-09-01T00:00:10Z",
    ...overrides,
  }) as MigrationJobInfo;

// History lives behind a tab, and bits-ui renders only the active one.
const openHistory = async () => {
  const tab = page.getByRole("tab", { name: /History/ });
  await expect.element(tab).toBeVisible();
  await tab.click();
};

describe("settings/migration history", () => {
  // A read-only API secret cannot list sign-ins, so almost every hosted site finishes an import
  // with a message. Colouring the presence of a message as an error would flag them all.
  it("shows a skip-only summary without the error colour", async () => {
    history = [
      entry({
        errorMessage:
          "6 of 7 collections imported, 1 skipped. Skipped: listing the people and devices that can sign in needs an admin API secret.",
        hasFailures: false,
      }),
    ];

    render(MigrationPage, {});
    await openHistory();

    const summary = page.getByText(/6 of 7 collections imported/);
    await expect.element(summary).toBeVisible();
    await expect.element(summary).not.toHaveClass("text-destructive");
  });

  it("shows a summary naming a failed collection in the error colour", async () => {
    history = [
      entry({
        errorMessage:
          "1 of 2 collections imported, 1 failed. treatments: Nightscout answered with a server error (500). It may be down or restarting; try again shortly.",
        hasFailures: true,
      }),
    ];

    render(MigrationPage, {});
    await openHistory();

    const summary = page.getByText(/1 of 2 collections imported/);
    await expect.element(summary).toBeVisible();
    await expect.element(summary).toHaveClass("text-destructive");
  });
});

describe("settings/migration completion moment", () => {
  const moment = () => page.getByTestId("migration-complete");

  const finishRunning = (finished: Partial<MigrationJobInfo>) => {
    history = [entry({ state: MigrationJobState.Running, completedAt: undefined })];
    polled = {
      status: { jobId: entry({}).id, state: finished.state ?? MigrationJobState.Completed },
      history: [entry(finished)],
    };
  };

  it("paints when a watched run completes cleanly", async () => {
    finishRunning({ hasFailures: false });

    render(MigrationPage, {});

    await expect.element(moment()).toBeVisible();
    await expect.element(moment()).toHaveTextContent("Migration complete");
  });

  it("stays quiet when a watched run completes with a failed collection", async () => {
    finishRunning({ hasFailures: true, errorMessage: "1 of 2 collections imported, 1 failed." });

    render(MigrationPage, {});
    await openHistory();

    await expect.element(page.getByText(/1 of 2 collections imported/)).toBeVisible();
    await expect.element(moment()).not.toBeInTheDocument();
  });

  it.each([MigrationJobState.Failed, MigrationJobState.Cancelled, MigrationJobState.Interrupted])(
    "stays quiet when a watched run ends %s",
    async (state) => {
      finishRunning({ state });

      render(MigrationPage, {});
      await openHistory();

      await expect.element(page.getByRole("tabpanel")).toBeVisible();
      await expect.element(moment()).not.toBeInTheDocument();
    }
  );

  it("stays quiet for a run that had already completed before the page opened", async () => {
    history = [entry({ hasFailures: false })];

    render(MigrationPage, {});
    await openHistory();

    await expect.element(page.getByText("mynightscout.example")).toBeVisible();
    await expect.element(moment()).not.toBeInTheDocument();
  });
});

describe("settings/migration running job", () => {
  beforeEach(() => {
    polled = null;
    remote.historyCalls = 0;
    remote.statusCalls = 0;
    remote.statusError = undefined;
    remote.historyGate = undefined;
    remote.status = {
      jobId: "22222222-2222-2222-2222-222222222222",
      state: MigrationJobState.Running,
      progressPercentage: 42.4242,
      phase: MigrationPhase.Importing,
      currentCollection: "entries",
      collectionProgress: {
        entries: {
          collectionName: "entries",
          totalDocuments: 1000,
          documentsMigrated: 424,
          progressPercentage: 42.4,
        },
      },
    };
    remote.startResult = undefined;
    remote.enhanceCallback = undefined;
    remote.onCancel = undefined;
  });

  it("renders the page with progress while the job is still running", async () => {
    history = [
      entry({
        id: "22222222-2222-2222-2222-222222222222",
        state: MigrationJobState.Running,
      }),
    ];

    render(MigrationPage, {});

    await expect.element(page.getByRole("tab", { name: /History/ })).toBeVisible();
    await page.getByRole("tab", { name: /Progress/ }).click();
    await expect.element(page.getByText("424 / 1,000 records")).toBeVisible();
    await expect.element(page.getByText("42%").first()).toBeVisible();
  });

  // The server ends the run; the page has to stop showing it as running, or its Start button
  // stays disabled until a reload.
  it("shows a canceled run as ended", async () => {
    history = [
      entry({
        id: "22222222-2222-2222-2222-222222222222",
        state: MigrationJobState.Running,
      }),
    ];
    remote.onCancel = () => {
      remote.status = { ...remote.status, state: MigrationJobState.Cancelled, phase: undefined };
    };

    render(MigrationPage, {});
    await page.getByRole("tab", { name: /Progress/ }).click();
    await page.getByRole("button", { name: "Cancel migration" }).click();

    await expect.element(page.getByText("Last migration")).toBeVisible();
    await expect.element(page.getByText("Canceled")).toBeVisible();
    await expect
      .element(page.getByRole("button", { name: "Cancel migration" }))
      .not.toBeInTheDocument();
    await expect.element(page.getByText("Active", { exact: true })).not.toBeInTheDocument();
  });

  it("keeps a run that failed on the Progress tab with what went wrong", async () => {
    history = [
      entry({
        id: "22222222-2222-2222-2222-222222222222",
        state: MigrationJobState.Running,
      }),
    ];
    remote.status = {
      jobId: "22222222-2222-2222-2222-222222222222",
      state: MigrationJobState.Completed,
      hasFailures: true,
      errorMessage: "1 of 2 collections imported, 1 failed.",
      collectionProgress: {
        treatments: {
          collectionName: "treatments",
          isComplete: true,
          failureReason: "Could not reach your Nightscout server.",
        },
      },
    };

    render(MigrationPage, {});
    await page.getByRole("tab", { name: /Progress/ }).click();

    await expect
      .element(page.getByText("1 of 2 collections imported, 1 failed."))
      .toHaveClass("text-destructive");
    await expect.element(page.getByText("Could not reach your Nightscout server.")).toBeVisible();
  });

  it("switches to Progress as soon as a started job has an id", async () => {
    history = [];
    remote.startResult = { id: "22222222-2222-2222-2222-222222222222" };

    render(MigrationPage, {});
    await expect.element(page.getByRole("tab", { name: /History/ })).toBeVisible();

    await remote.enhanceCallback!({ submit: () => Promise.resolve() });

    await expect
      .element(page.getByRole("tab", { name: /Progress/ }))
      .toHaveAttribute("data-state", "active");
    await expect.element(page.getByText("424 / 1,000 records")).toBeVisible();
  });

  it("shows why the server refused to start the import", async () => {
    history = [];

    render(MigrationPage, {});
    await expect.element(page.getByRole("tab", { name: /History/ })).toBeVisible();

    await remote.enhanceCallback!({
      submit: () =>
        Promise.reject({
          status: 400,
          body: { message: "The Nightscout address is not reachable" },
        }),
    });

    await expect.element(page.getByText("The Nightscout address is not reachable")).toBeVisible();
  });

  it("stops polling when the page is unmounted", async () => {
    history = [
      entry({
        id: "22222222-2222-2222-2222-222222222222",
        state: MigrationJobState.Running,
      }),
    ];

    const { unmount } = render(MigrationPage, {});
    await vi.waitFor(() => expect(remote.statusCalls).toBe(1));

    unmount();
    await new Promise((resolve) => setTimeout(resolve, 2500));

    expect(remote.statusCalls).toBe(1);
  });

  it("does not start polling when unmounted while the load is still in flight", async () => {
    history = [
      entry({
        id: "22222222-2222-2222-2222-222222222222",
        state: MigrationJobState.Running,
      }),
    ];
    let release!: () => void;
    remote.historyGate = new Promise<void>((resolve) => {
      release = resolve;
    });

    const { unmount } = render(MigrationPage, {});
    await vi.waitFor(() => expect(remote.historyCalls).toBe(1));
    unmount();
    release();
    await new Promise((resolve) => setTimeout(resolve, 2500));

    expect(remote.statusCalls).toBe(0);
  });

  it("shows the error when reading the job status fails", async () => {
    history = [
      entry({
        id: "22222222-2222-2222-2222-222222222222",
        state: MigrationJobState.Running,
      }),
    ];
    remote.statusError = new Error("status unavailable");

    render(MigrationPage, {});

    await expect
      .element(page.getByText("Failed to read migration status"), { timeout: 15000 })
      .toBeVisible();
    expect(remote.statusCalls).toBeGreaterThan(1);
  }, 20000);
});

describe("settings/migration source the server gives", () => {
  const sentUrls = () =>
    Array.from(
      document.querySelectorAll<HTMLInputElement>('input[name="nightscoutUrl"]'),
      (input) => input.value
    );

  beforeEach(() => {
    history = [];
    polled = null;
    remote.pending = {
      hasPendingConfig: true,
      mode: MigrationMode.Api,
      nightscoutUrl: "mine.example/…",
    };
  });

  afterEach(() => {
    remote.pending = { hasPendingConfig: false };
  });

  it("shows the server's address as its host and sends no URL, so the API reads its own", async () => {
    render(MigrationPage, {});

    await expect
      .element(page.getByTestId("configured-nightscout-url"))
      .toHaveTextContent("mine.example/…");
    await expect.element(page.getByRole("button", { name: "Change address" })).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Test connection" })).toBeEnabled();
    expect(page.getByRole("textbox", { name: "Nightscout URL" }).elements()).toHaveLength(0);
    expect(sentUrls()).toEqual([]);
  });

  it("sends the typed URL once the viewer presses Change address", async () => {
    render(MigrationPage, {});

    await page.getByRole("button", { name: "Change address" }).click();
    const input = page.getByRole("textbox", { name: "Nightscout URL" });
    await expect.element(input).toHaveValue("");
    await expect.element(page.getByRole("button", { name: "Test connection" })).toBeDisabled();
    await input.fill("https://other.example/ns");

    await expect.poll(sentUrls).toEqual(["https://other.example/ns", "https://other.example/ns"]);
  });

  it("goes back to the server's address when the viewer keeps it", async () => {
    render(MigrationPage, {});

    await page.getByRole("button", { name: "Change address" }).click();
    await page.getByRole("textbox", { name: "Nightscout URL" }).fill("https://other.example/ns");
    await page.getByRole("button", { name: "Keep current address" }).click();

    await expect
      .element(page.getByTestId("configured-nightscout-url"))
      .toHaveTextContent("mine.example/…");
    expect(sentUrls()).toEqual([]);
  });
});

describe("settings/migration status", () => {
  beforeEach(() => {
    history = [];
    polled = null;
    transition.status = {
      migration: { isComplete: true, recordCounts: { entries: 1200 } },
      writeBack: { circuitBreakerOpen: false },
      recommendation: { status: "almost-ready", stabilityDaysRemaining: 2, blockers: [] },
    };
  });

  it("shows disconnect readiness on the Status tab", async () => {
    render(MigrationPage, {});

    const tab = page.getByRole("tab", { name: /Status/ });
    await expect.element(tab).toBeVisible();
    await tab.click();

    await expect.element(page.getByText("Almost ready")).toBeVisible();
    await expect.element(page.getByText("entries", { exact: true })).toBeVisible();
  });

  const showBlockers = async (
    blockers: DisconnectBlocker[],
    extra: Partial<NightscoutTransitionStatus> = {}
  ) => {
    const current = transition.status as NightscoutTransitionStatus;
    transition.status = {
      ...current,
      ...extra,
      writeBack: { ...current.writeBack, ...extra.writeBack },
      recommendation: { status: "not-ready", blockers },
    };
    render(MigrationPage, {});
    const tab = page.getByRole("tab", { name: /Status/ });
    await expect.element(tab).toBeVisible();
    await tab.click();
  };

  it("names a missing API secret as the reason write-back is paused", async () => {
    await showBlockers([DisconnectBlocker.WriteBackPaused], {
      writeBack: { pause: ConnectorWriteBackPause.NeedsApiSecret },
    });

    await expect
      .element(
        page.getByText(
          "Write-back is paused. The source refused a write because no API secret is set. Save the connector settings with the correct API secret to start write-back again."
        )
      )
      .toBeVisible();
    await expect.element(page.getByText("Paused", { exact: true })).toBeVisible();
    await expect.element(page.getByText("Healthy", { exact: true })).not.toBeInTheDocument();
  });

  it("names a refused API secret as the reason write-back is paused", async () => {
    await showBlockers([DisconnectBlocker.WriteBackPaused], {
      writeBack: { pause: ConnectorWriteBackPause.ApiSecretRefused },
    });

    await expect
      .element(
        page.getByText(
          "Write-back is paused. The source refused the API secret. Save the connector settings with the correct API secret to start write-back again."
        )
      )
      .toBeVisible();
    await expect.element(page.getByText("Paused", { exact: true })).toBeVisible();
    await expect.element(page.getByText("Healthy", { exact: true })).not.toBeInTheDocument();
  });

  it("shows the compatibility score in the compatibility blocker", async () => {
    await showBlockers([DisconnectBlocker.CompatibilityBelowThreshold], {
      compatibility: { proxyEnabled: true, compatibilityScore: 91.26, totalComparisons: 10 },
    });

    await expect
      .element(page.getByText("API compatibility is 91.3%. Look at the differences."))
      .toBeVisible();
  });

  it("shows the compatibility blocker without a score when none is sent", async () => {
    await showBlockers([DisconnectBlocker.CompatibilityBelowThreshold], {
      compatibility: { proxyEnabled: true, totalComparisons: 0, discrepancies: 0 },
    });

    await expect
      .element(page.getByText("API compatibility is too low. Look at the differences."))
      .toBeVisible();
  });

  it("labels an open breaker as failing, not paused", async () => {
    await showBlockers([DisconnectBlocker.WriteBackUnhealthy], {
      writeBack: { circuitBreakerOpen: true },
    });

    await expect.element(page.getByText("Failing", { exact: true })).toBeVisible();
    await expect.element(page.getByText("Paused", { exact: true })).not.toBeInTheDocument();
    await expect.element(page.getByText("Healthy", { exact: true })).not.toBeInTheDocument();
  });

  it("labels a write-back with no pause and a closed breaker as healthy", async () => {
    await showBlockers([DisconnectBlocker.MigrationNotStarted]);

    await expect.element(page.getByText("Healthy", { exact: true })).toBeVisible();
  });

  it.each([
    [DisconnectBlocker.ConnectorNotConfigured, "The Nightscout connector is not configured."],
    [DisconnectBlocker.WriteBackUnhealthy, "The write-back connection is failing."],
    [DisconnectBlocker.WriteBackNotEnabled, "Write-back is turned off."],
  ])("shows its own text for the %s blocker", async (blocker, text) => {
    await showBlockers([blocker]);

    await expect.element(page.getByText(text)).toBeVisible();
  });

  it("shows plain text for a blocker without data", async () => {
    await showBlockers([DisconnectBlocker.MigrationNotStarted]);

    await expect
      .element(page.getByText("Nocturne has not imported your history yet."))
      .toBeVisible();
  });

  it.each([
    [CompatibilityBand.Excellent, "Excellent", "bg-primary"],
    [CompatibilityBand.Good, "Good", "bg-primary"],
    [CompatibilityBand.Fair, "Fair", "bg-secondary"],
    [CompatibilityBand.Poor, "Poor", "bg-destructive"],
    [CompatibilityBand.Critical, "Critical", "bg-destructive"],
    [CompatibilityBand.NoData, "No data", "bg-secondary"],
  ])("labels the served %s band %s and gives it the %s badge", async (band, label, color) => {
    await showBlockers([], {
      compatibility: { proxyEnabled: true, compatibilityScore: 82, band, totalComparisons: 10 },
    });

    const badge = page.getByTestId("compatibility-badge");
    await expect.element(badge).toHaveTextContent(label);
    await expect.element(badge).toHaveClass(color);
  });

  it("shows the no data band when the status carries none", async () => {
    await showBlockers([], { compatibility: { proxyEnabled: true } });

    await expect.element(page.getByTestId("compatibility-badge")).toHaveTextContent("No data");
  });

  it("shows no write-back request counts", async () => {
    await showBlockers([]);

    await expect.element(page.getByText("Write-back health")).toBeVisible();
    expect(page.getByText("Requests", { exact: true }).elements()).toHaveLength(0);
    expect(page.getByText("Succeeded", { exact: true }).elements()).toHaveLength(0);
    expect(page.getByText("Failed", { exact: true }).elements()).toHaveLength(0);
  });
});
