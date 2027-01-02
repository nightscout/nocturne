import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, vi, beforeEach, afterEach } from "vitest";
import {
  ConnectorWriteBackPause,
  DisconnectBlocker,
  MigrationConnectionFailure,
  MigrationFailureCause,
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
  testEnhance: undefined as undefined | ((args: { submit: () => Promise<void> }) => Promise<void>),
  testResult: undefined as Record<string, unknown> | undefined,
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
    testConnection: {
      ...inertForm,
      get result() {
        return remote.testResult;
      },
      enhance: (callback: typeof remote.testEnhance) => {
        remote.testEnhance = callback;
        return {};
      },
    },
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
        hasUnimportedCollections: true,
        hasFailures: false,
      }),
    ];

    await render(MigrationPage, {});
    await openHistory();

    const summary = page.getByText("Some collections were skipped.");
    await expect.element(summary).toBeVisible();
    await expect.element(summary).not.toHaveClass("text-destructive");
  });

  it("shows a summary naming a failed collection in the error colour", async () => {
    history = [
      entry({
        hasUnimportedCollections: true,
        hasFailures: true,
      }),
    ];

    await render(MigrationPage, {});
    await openHistory();

    const summary = page.getByText(
      "Some collections were not imported. Start the import again to retry them."
    );
    await expect.element(summary).toBeVisible();
    await expect.element(summary).toHaveClass("text-destructive");
  });

  it("gives the number of records a run could not import, and none for a run that took all", async () => {
    history = [
      entry({ documentsFailed: 3 }),
      entry({ id: "22222222-2222-2222-2222-222222222222", documentsFailed: 0 }),
    ];

    await render(MigrationPage, {});
    await openHistory();

    await expect.element(page.getByText("3 records could not be imported.")).toBeVisible();
    expect(page.getByText(/could not be imported/).elements()).toHaveLength(1);
    await expect.element(page.getByText(/Start the import again/)).not.toBeInTheDocument();
  });

  // A server of an earlier build may still send the stored text. The page shows its own sentence.
  it("shows one fixed sentence for a failed run, not text the server sent", async () => {
    history = [
      entry({
        state: MigrationJobState.Failed,
        hasFailures: true,
        ...({
          errorMessage: "Could not connect to mongodb://owner:hunter2@db.example/ns",
        } as object),
      }),
    ];

    await render(MigrationPage, {});
    await openHistory();

    const note = page.getByText(
      "The import failed. Check the source details, then start it again."
    );
    await expect.element(note).toBeVisible();
    await expect.element(note).toHaveClass("text-destructive");
    await expect.element(page.getByText(/hunter2/)).not.toBeInTheDocument();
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

    await render(MigrationPage, {});

    await expect.element(moment()).toBeVisible();
    await expect.element(moment()).toMatchTextContent("Migration complete");
  });

  it("stays quiet when a watched run completes with a failed collection", async () => {
    finishRunning({ hasFailures: true, hasUnimportedCollections: true });

    await render(MigrationPage, {});
    await openHistory();

    await expect.element(page.getByText(/Some collections were not imported/)).toBeVisible();
    await expect.element(moment()).not.toBeInTheDocument();
  });

  it.each([MigrationJobState.Failed, MigrationJobState.Cancelled, MigrationJobState.Interrupted])(
    "stays quiet when a watched run ends %s",
    async (state) => {
      finishRunning({ state });

      await render(MigrationPage, {});
      await openHistory();

      await expect.element(page.getByRole("tabpanel")).toBeVisible();
      await expect.element(moment()).not.toBeInTheDocument();
    }
  );

  it("stays quiet for a run that had already completed before the page opened", async () => {
    history = [entry({ hasFailures: false })];

    await render(MigrationPage, {});
    await openHistory();

    await expect.element(page.getByText("mynightscout.example")).toBeVisible();
    await expect.element(moment()).not.toBeInTheDocument();
  });
});

describe("settings/migration running job", () => {
  beforeEach(() => {
    polled = null;
    remote.testResult = undefined;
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

    await render(MigrationPage, {});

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

    await render(MigrationPage, {});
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
      hasUnimportedCollections: true,
      errorMessage: "Could not connect to mongodb://owner:hunter2@db.example/ns",
      collectionProgress: {
        treatments: {
          collectionName: "treatments",
          isComplete: true,
          failureCause: MigrationFailureCause.Unreachable,
          failureReason: "Could not connect to mongodb://owner:hunter2@db.example/ns",
        },
      },
    };

    await render(MigrationPage, {});
    await page.getByRole("tab", { name: /Progress/ }).click();

    await expect
      .element(
        page.getByText("Some collections were not imported. Start the import again to retry them.")
      )
      .toHaveClass("text-destructive");
    await expect
      .element(
        page.getByText(
          "Nocturne could not reach Nightscout. Check the address, or start the import again later."
        )
      )
      .toBeVisible();
    await expect.element(page.getByText(/hunter2/)).not.toBeInTheDocument();
  });

  it("gives a failed run in the history its own cause", async () => {
    history = [
      entry({
        state: MigrationJobState.Failed,
        failureCause: MigrationFailureCause.ApiSecretRejected,
      }),
    ];

    await render(MigrationPage, {});
    await page.getByRole("tab", { name: /History/ }).click();

    await expect.element(page.getByText(/^Nightscout refused access to this data/)).toBeVisible();
    await expect.element(page.getByText(/Try again/)).not.toBeInTheDocument();
  });

  it("switches to Progress as soon as a started job has an id", async () => {
    history = [];
    remote.startResult = { id: "22222222-2222-2222-2222-222222222222" };

    await render(MigrationPage, {});
    await expect.element(page.getByRole("tab", { name: /History/ })).toBeVisible();

    await remote.enhanceCallback!({ submit: () => Promise.resolve() });

    await expect
      .element(page.getByRole("tab", { name: /Progress/ }))
      .toHaveAttribute("data-state", "active");
    await expect.element(page.getByText("424 / 1,000 records")).toBeVisible();
  });

  it.each([
    ["migration_url_invalid", "The Nightscout URL must start with http:// or https://."],
    ["migration_url_missing", "Enter the Nightscout URL."],
    ["migration_mongo_connection_missing", "Enter the MongoDB connection string."],
    ["migration_mongo_database_missing", "Enter the MongoDB database name."],
    ["migration_connector_not_saved", "Your Nightscout connection is not saved yet."],
    [
      "migration_connector_no_url",
      "Your Nightscout connection has no URL. Enter it in the connection settings.",
    ],
    ["migration_already_running", "An import is already running. Wait for it to finish."],
    [undefined, "Failed to start migration"],
    ["not_a_known_code", "Failed to start migration"],
  ])("shows one fixed sentence for a refused start (%s)", async (code, sentence) => {
    history = [];

    await render(MigrationPage, {});
    await expect.element(page.getByRole("tab", { name: /History/ })).toBeVisible();

    await remote.enhanceCallback!({
      submit: () =>
        Promise.reject({
          status: 400,
          body: {
            message: "Could not connect to mongodb://owner:hunter2@db.example/ns",
            ...(code ? { code } : {}),
          },
        }),
    });

    await expect.element(page.getByText(sentence)).toBeVisible();
    await expect.element(page.getByText(/hunter2/)).not.toBeInTheDocument();
  });

  it.each([
    [1, 1, "Connected. Found 1 entry and 1 treatment."],
    [1200, 2, "Connected. Found 1,200 entries and 2 treatments."],
  ])(
    "counts %i entries and %i treatments of a MongoDB",
    async (entryCount, treatmentCount, text) => {
      history = [];
      remote.testResult = { isSuccess: true, entryCount, treatmentCount };

      await render(MigrationPage, {});
      await expect.element(page.getByRole("tab", { name: /History/ })).toBeVisible();
      await remote.testEnhance!({ submit: () => Promise.resolve() });

      await expect.element(page.getByText(text)).toBeVisible();
    }
  );

  it("shows the fallback, not the server's text, for a refused connection test", async () => {
    history = [];
    remote.testResult = undefined;

    await render(MigrationPage, {});
    await expect.element(page.getByRole("tab", { name: /History/ })).toBeVisible();
    await remote.testEnhance!({
      submit: () =>
        Promise.reject({
          status: 400,
          body: { message: "Could not connect to mongodb://owner:hunter2@db.example/ns" },
        }),
    });

    await expect.element(page.getByText("Connection test failed")).toBeVisible();
    await expect.element(page.getByText(/hunter2/)).not.toBeInTheDocument();
  });

  it.each([
    [
      MigrationConnectionFailure.Unreachable,
      "Nocturne could not reach Nightscout. Check the URL and that the site is online.",
    ],
    [MigrationConnectionFailure.MongoDatabaseNameMissing, "Enter the MongoDB database name."],
    [undefined, "The connection test failed. Check the details and try again."],
    ["NotAReason", "The connection test failed. Check the details and try again."],
  ])("shows one fixed sentence for a failed connection test (%s)", async (failure, sentence) => {
    history = [];
    remote.testResult = {
      isSuccess: false,
      failure,
      errorMessage: "Could not connect to mongodb://owner:hunter2@db.example/ns",
    };

    await render(MigrationPage, {});
    await expect.element(page.getByRole("tab", { name: /History/ })).toBeVisible();
    await remote.testEnhance!({ submit: () => Promise.resolve() });

    await expect.element(page.getByText(sentence)).toBeVisible();
    await expect.element(page.getByText(/hunter2/)).not.toBeInTheDocument();
  });

  it("stops polling when the page is unmounted", async () => {
    history = [
      entry({
        id: "22222222-2222-2222-2222-222222222222",
        state: MigrationJobState.Running,
      }),
    ];

    const { unmount } = await render(MigrationPage, {});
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

    const { unmount } = await render(MigrationPage, {});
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

    await render(MigrationPage, {});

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
    await render(MigrationPage, {});

    await expect
      .element(page.getByTestId("configured-nightscout-url"))
      .toMatchTextContent("mine.example/…");
    await expect.element(page.getByRole("button", { name: "Change address" })).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Test connection" })).toBeEnabled();
    expect(page.getByRole("textbox", { name: "Nightscout URL" }).elements()).toHaveLength(0);
    expect(sentUrls()).toEqual([]);
  });

  it("sends the typed URL once the viewer presses Change address", async () => {
    await render(MigrationPage, {});

    await page.getByRole("button", { name: "Change address" }).click();
    const input = page.getByRole("textbox", { name: "Nightscout URL" });
    await expect.element(input).toHaveValue("");
    await expect.element(page.getByRole("button", { name: "Test connection" })).toBeDisabled();
    await input.fill("https://other.example/ns");

    await expect.poll(sentUrls).toEqual(["https://other.example/ns", "https://other.example/ns"]);
  });

  it("goes back to the server's address when the viewer keeps it", async () => {
    await render(MigrationPage, {});

    await page.getByRole("button", { name: "Change address" }).click();
    await page.getByRole("textbox", { name: "Nightscout URL" }).fill("https://other.example/ns");
    await page.getByRole("button", { name: "Keep current address" }).click();

    await expect
      .element(page.getByTestId("configured-nightscout-url"))
      .toMatchTextContent("mine.example/…");
    expect(sentUrls()).toEqual([]);
  });
});

describe("settings/migration credentials the server holds", () => {
  /** What each of the two forms sends for a field; a missing entry is a field that is not sent. */
  const sent = (name: string) =>
    Array.from(
      document.querySelectorAll<HTMLInputElement>(`input[name="${name}"]`),
      (input) => input.value
    );
  const test = () => page.getByRole("button", { name: "Test connection" });
  const start = () => page.getByRole("button", { name: "Start migration" });
  const secretLine = () => page.getByTestId("configured-api-secret");
  const secretField = () => page.getByLabelText(/^API secret/);
  const mongoLine = () => page.getByTestId("configured-mongo-connection");
  const mongoField = () => page.getByLabelText("MongoDB connection string");
  const databaseText = () => page.getByTestId("configured-mongo-database");
  const databaseField = () => page.getByRole("textbox", { name: "Database name" });
  const press = (name: string) => page.getByRole("button", { name, exact: true }).click();
  const passTest = () => remote.testEnhance!({ submit: () => Promise.resolve() });

  const api = {
    hasPendingConfig: true,
    mode: MigrationMode.Api,
    nightscoutUrl: "mine.example",
    hasApiSecret: true,
  };
  const mongo = {
    hasPendingConfig: true,
    mode: MigrationMode.MongoDb,
    hasMongoConnectionString: true,
    mongoDatabaseName: "server-db",
  };

  beforeEach(() => {
    history = [];
    polled = null;
    remote.pending = api;
    remote.testResult = { isSuccess: true };
  });

  afterEach(() => {
    remote.pending = { hasPendingConfig: false };
    remote.testResult = undefined;
  });

  it("tests and starts with the server's address and secret with nothing typed", async () => {
    await render(MigrationPage, {});

    await expect.element(secretLine()).toMatchTextContent("The server holds the API secret.");
    await expect.element(secretField()).not.toBeInTheDocument();
    await expect.element(test()).toBeEnabled();
    expect(sent("nightscoutApiSecret")).toEqual(["", ""]);

    await passTest();
    await expect.element(start()).toBeEnabled();
  });

  it("opens the secret field, and goes back to the line with nothing typed", async () => {
    await render(MigrationPage, {});

    await press("Enter another secret");
    await expect
      .element(secretField())
      .toHaveAttribute("placeholder", "Leave blank to use the server's secret");
    await secretField().fill("typed");
    await expect.poll(() => sent("nightscoutApiSecret")).toEqual(["typed", "typed"]);

    await press("Keep server secret");
    await expect.element(secretLine()).toBeVisible();
    expect(sent("nightscoutApiSecret")).toEqual(["", ""]);
  });

  it("asks for a secret of its own at a typed address, and drops it with that address", async () => {
    await render(MigrationPage, {});

    await press("Enter another secret");
    await secretField().fill("for the server's address");
    await press("Change address");
    await expect.element(secretField()).toHaveValue("");
    await expect
      .element(secretField())
      .toHaveAttribute("placeholder", "Leave blank if the site needs none");
    await expect.element(secretLine()).not.toBeInTheDocument();
    await expect
      .element(page.getByRole("button", { name: "Keep server secret" }))
      .not.toBeInTheDocument();

    await secretField().fill("for the other address");
    await press("Keep current address");
    await expect.element(secretLine()).toBeVisible();
    expect(sent("nightscoutApiSecret")).toEqual(["", ""]);
  });

  it("shows the normal secret field when the server holds none", async () => {
    remote.pending = { ...api, hasApiSecret: false };
    await render(MigrationPage, {});

    await expect.element(secretField()).toBeVisible();
    await expect.element(secretLine()).not.toBeInTheDocument();
  });

  it("tests and starts with the server's connection string with nothing typed", async () => {
    remote.pending = mongo;
    await render(MigrationPage, {});

    await expect.element(mongoLine()).toMatchTextContent("The server holds the connection string.");
    await expect.element(databaseText()).toMatchTextContent("server-db");
    await expect.element(databaseField()).not.toBeInTheDocument();
    await expect.element(test()).toBeEnabled();
    expect(sent("mongoConnectionString")).toEqual(["", ""]);
    expect(sent("mongoDatabaseName")).toEqual(["server-db", "server-db"]);

    await passTest();
    await expect.element(start()).toBeEnabled();
  });

  it("asks for a database only beside a typed connection string", async () => {
    remote.pending = mongo;
    await render(MigrationPage, {});

    await press("Enter another connection string");
    await expect
      .element(mongoField())
      .toHaveAttribute("placeholder", "Leave blank to use the server's connection string");
    await expect.element(databaseText()).toBeVisible();
    await expect.element(test()).toBeEnabled();

    await mongoField().fill("mongodb://typed.example");
    await expect.element(databaseField()).toHaveValue("");
    await expect.element(test()).toBeDisabled();
    await databaseField().fill("typed-db");
    await expect.element(test()).toBeEnabled();
    expect(sent("mongoConnectionString")).toEqual(Array(2).fill("mongodb://typed.example"));
    expect(sent("mongoDatabaseName")).toEqual(["typed-db", "typed-db"]);

    await press("Keep server connection string");
    await expect.element(mongoLine()).toBeVisible();
    await expect.element(databaseText()).toMatchTextContent("server-db");
    expect(sent("mongoConnectionString")).toEqual(["", ""]);
    expect(sent("mongoDatabaseName")).toEqual(["server-db", "server-db"]);
  });

  it("asks for a database name when the server holds a connection string and no name", async () => {
    remote.pending = { ...mongo, mongoDatabaseName: undefined };
    await render(MigrationPage, {});

    await expect.element(mongoLine()).toBeVisible();
    await expect.element(databaseField()).toHaveValue("");
    await expect.element(test()).toBeDisabled();
    await databaseField().fill("typed-db");
    await expect.element(test()).toBeEnabled();
    expect(sent("mongoDatabaseName")).toEqual(["typed-db", "typed-db"]);

    await press("Enter another connection string");
    await expect.element(databaseField()).toHaveValue("typed-db");
    await mongoField().fill("mongodb://typed.example");
    await expect.element(databaseField()).toHaveValue("");
  });

  it("fills the database field when the server names one and no connection string", async () => {
    remote.pending = { ...mongo, hasMongoConnectionString: false };
    await render(MigrationPage, {});

    await expect.element(databaseField()).toHaveValue("server-db");
    await expect.element(mongoField()).toBeVisible();
    await expect.element(test()).toBeDisabled();
  });

  it("drops a test result when a typed value takes the place of the server's", async () => {
    await render(MigrationPage, {});
    await expect.element(secretLine()).toBeVisible();
    await passTest();
    await expect.element(page.getByText("Connection successful")).toBeVisible();

    await press("Enter another secret");
    await secretField().fill("typed");

    await expect.element(page.getByText("Connection successful")).not.toBeInTheDocument();
    await expect.element(start()).toBeDisabled();
  });

  it("drops a MongoDB test result when a typed connection string takes the server's place", async () => {
    remote.pending = mongo;
    await render(MigrationPage, {});
    await expect.element(mongoLine()).toBeVisible();
    await passTest();
    await expect.element(page.getByText("Connection successful")).toBeVisible();

    await press("Enter another connection string");
    await mongoField().fill("mongodb://typed.example");
    await databaseField().fill("server-db");

    await expect.element(test()).toBeEnabled();
    await expect.element(page.getByText("Connection successful")).not.toBeInTheDocument();
    await expect.element(start()).toBeDisabled();
  });
});

describe("settings/migration status", () => {
  beforeEach(() => {
    history = [];
    polled = null;
    transition.status = {
      migration: { isComplete: true, recordCounts: { entries: 1200 } },
      writeBack: { enabled: true, circuitBreakerOpen: false },
      recommendation: { status: "almost-ready", stabilityDaysRemaining: 2, blockers: [] },
    };
  });

  it("shows disconnect readiness on the Status tab", async () => {
    await render(MigrationPage, {});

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
    await render(MigrationPage, {});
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

  it("labels an open breaker as failing, not paused", async () => {
    await showBlockers([DisconnectBlocker.WriteBackUnhealthy], {
      writeBack: { circuitBreakerOpen: true },
    });

    await expect.element(page.getByText("Failing", { exact: true })).toBeVisible();
    await expect.element(page.getByText("Paused", { exact: true })).not.toBeInTheDocument();
    await expect.element(page.getByText("Healthy", { exact: true })).not.toBeInTheDocument();
  });

  it("labels write-back that sends nothing as off, also when its breaker is still open", async () => {
    await showBlockers([DisconnectBlocker.ConnectorNotConfigured], {
      writeBack: { enabled: false, circuitBreakerOpen: true },
    });

    await expect.element(page.getByText("Off", { exact: true })).toBeVisible();
    await expect.element(page.getByText("Failing", { exact: true })).not.toBeInTheDocument();
    await expect.element(page.getByText("Healthy", { exact: true })).not.toBeInTheDocument();
  });

  it("labels a write-back with no pause and a closed breaker as healthy", async () => {
    await showBlockers([DisconnectBlocker.MigrationNotStarted]);

    await expect.element(page.getByText("Healthy", { exact: true })).toBeVisible();
  });

  it.each([
    [
      DisconnectBlocker.ConnectorNotConfigured,
      "The Nightscout connector is off or is not set up correctly.",
    ],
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

  it("shows no write-back request counts", async () => {
    await showBlockers([]);

    await expect.element(page.getByText("Write-back health")).toBeVisible();
    expect(page.getByText("Requests", { exact: true }).elements()).toHaveLength(0);
    expect(page.getByText("Succeeded", { exact: true }).elements()).toHaveLength(0);
    expect(page.getByText("Failed", { exact: true }).elements()).toHaveLength(0);
  });
});
