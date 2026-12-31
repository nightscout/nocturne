import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { page as pageState } from "$app/state";
import { afterEach, describe, it, expect, beforeEach, vi } from "vitest";
import { UpsertTimezoneEntryRequestSchema } from "@nocturne/api-client/schemas";
import { pendingQuery, remoteQueryError } from "#lib/test-stubs/remote-resource.js";
import { RecorrectOutcomeKind } from "#lib/api/index.js";
import { formatDateTime, formatMediumDate } from "#lib/utils/formatting.js";

const state = vi.hoisted(() => ({
  connectors: [] as { connectorId: string; displayName: string; leavesDataBefore?: string }[],
  outcomes: [] as {
    connectorId: string;
    outcome: RecorrectOutcomeKind;
    unreadBefore?: string;
    unreadable?: number;
    unreadableDoses?: number;
  }[],
  startedAt: undefined as string | undefined,
  isRunning: false,
  historyChanged: false,
  progressError: undefined as unknown,
  reads: 0,
  recorrect: vi.fn(),
  query: undefined as unknown,
  unread: undefined as unknown,
  timeline: [] as { id: string; timezone: string; effectiveFrom: string }[],
  question: null as { entryId: string; isGuess: boolean; choices: string[] } | null,
  upsert: vi.fn(),
}));

vi.mock("#lib/api/generated/timezoneTimelines.generated.remote.js", async () => {
  const { remoteQuery, remoteCommand } = await import("#lib/test-stubs/remote-resource.js");
  const progress = remoteQuery(
    () => ({
      isRunning: state.isRunning,
      historyChanged: state.historyChanged,
      startedAt: state.startedAt,
      outcomes: state.outcomes.map((o) => ({
        ...o,
        displayName: state.connectors.find((c) => c.connectorId === o.connectorId)?.displayName,
      })),
    }),
    { error: () => state.progressError, refresh: () => void state.reads++ }
  );
  return {
    getTimeline: () => state.unread ?? remoteQuery(() => state.timeline),
    getConnectors: () =>
      (state.query as (() => unknown) | undefined)?.() ?? remoteQuery(() => state.connectors),
    getQuestion: () => remoteQuery(() => ({ question: state.question })),
    upsert: remoteCommand((arg) => {
      UpsertTimezoneEntryRequestSchema.parse(arg);
      return state.upsert(arg);
    }),
    remove: remoteCommand(() => undefined),
    getRecorrection: () => progress,
    recorrect: remoteCommand(async (arg) => {
      await state.recorrect(arg);
      await progress.refresh();
    }),
  };
});
vi.mock(
  "#lib/components/patient/TimezoneCombobox.svelte",
  () => import("#lib/test-stubs/Empty.test-stub.svelte")
);

import Page from "./+page.svelte";

describe("timezone history page", () => {
  beforeEach(() => {
    pageState.data = { effectivePermissions: ["therapy.readwrite"] };
    state.timeline = [];
    state.connectors = [];
    state.outcomes = [];
    state.query = undefined;
    state.question = null;
    state.upsert.mockReset().mockReturnValue({});
    state.startedAt = undefined;
    state.isRunning = false;
    state.historyChanged = false;
    state.progressError = undefined;
    state.reads = 0;
    state.recorrect.mockReset();
  });
  afterEach(() => vi.useRealTimers());

  const STARTED = "2026-02-03T04:05:00Z";

  it("names every listed connector in the intro and the card", async () => {
    state.connectors = [
      { connectorId: "glooko", displayName: "Glooko" },
      { connectorId: "tandem", displayName: "Tandem Source" },
    ];
    await render(Page);
    await expect
      .element(
        page.getByText("These sources record times in local clock time: Glooko and Tandem Source.")
      )
      .toBeInTheDocument();
    await expect
      .element(
        page.getByText(
          /does not correct all the data that is already stored\.\s+Re-import Glooko and Tandem Source data\s+to correct it/
        )
      )
      .toBeInTheDocument();
    await expect.element(page.getByRole("button", { name: "Re-import data" })).toBeInTheDocument();
  });

  it("shows the history to a reader who cannot change it, with no action", async () => {
    pageState.data = { effectivePermissions: ["therapy.read"] };
    state.connectors = [{ connectorId: "glooko", displayName: "Glooko" }];
    state.timeline = [
      { id: "t1", timezone: "Pacific/Auckland", effectiveFrom: "2026-02-03T04:05:00Z" },
    ];
    await render(Page);

    await expect.element(page.getByText("Pacific/Auckland")).toBeVisible();
    await expect.element(page.getByText("You can see this page but not change it.")).toBeVisible();
    expect(page.getByRole("button").elements()).toHaveLength(0);
    expect(page.getByLabelText(/Arrived/).elements()).toHaveLength(0);
    expect(page.getByText(/Add an entry when/).elements()).toHaveLength(0);
  });

  describe("with a question about the first entry", () => {
    const id = "0198c0de-0000-7000-8000-000000000001";
    const origin = { id, timezone: "Australia/Sydney", effectiveFrom: "0001-01-01T00:00:00" };
    const choices = ["Australia/Sydney", "Australia/Brisbane"];

    beforeEach(() => {
      state.timeline = [origin];
    });

    it.each([
      ["Keep Australia/Sydney", "Australia/Sydney"],
      ["Use Australia/Brisbane", "Australia/Brisbane"],
    ])("asks for the zone of a guess, and %s saves the same entry", async (name, zone) => {
      state.question = { entryId: id, isGuess: true, choices };
      await render(Page);
      await expect.element(page.getByText("Is Australia/Sydney correct?")).toBeVisible();
      await page.getByRole("button", { name }).click();

      expect(state.upsert.mock.calls).toEqual([
        [{ id, effectiveFrom: "0001-01-01T00:00:00Z", timezone: zone }],
      ]);
    });

    it("names both zones when the settings differ, and lets a person who moved keep the stored one", async () => {
      state.question = { entryId: id, isGuess: false, choices };
      await render(Page);

      await expect
        .element(page.getByText(/the timezone in your settings is\s+Australia\/Brisbane/))
        .toBeVisible();
      await expect.element(page.getByText(/If you moved, keep\s+Australia\/Sydney/)).toBeVisible();
      await expect
        .element(page.getByRole("button", { name: "Use Australia/Brisbane" }))
        .toBeVisible();
      await page.getByRole("button", { name: "Keep Australia/Sydney" }).click();

      expect(state.upsert.mock.calls[0]?.[0]).toMatchObject({ id, timezone: "Australia/Sydney" });
    });

    it("says when the zone could not be saved", async () => {
      state.question = { entryId: id, isGuess: true, choices };
      state.upsert.mockRejectedValue(new Error("down"));
      await render(Page);
      await page.getByRole("button", { name: "Use Australia/Brisbane" }).click();

      await expect.element(page.getByRole("alert")).toBeVisible();
    });

    it("does not ask a reader who cannot change it", async () => {
      pageState.data = { effectivePermissions: ["therapy.read"] };
      state.question = { entryId: id, isGuess: true, choices };
      await render(Page);

      await expect
        .element(page.getByText("You can see this page but not change it."))
        .toBeVisible();
      expect(page.getByTestId("timezone-question").elements()).toHaveLength(0);
    });
  });

  it("offers a writer the delete, the add and the re-import", async () => {
    state.connectors = [{ connectorId: "glooko", displayName: "Glooko" }];
    state.timeline = [
      { id: "t1", timezone: "Pacific/Auckland", effectiveFrom: "2026-02-03T04:05:00Z" },
    ];
    await render(Page);

    for (const name of ["Delete entry", "Add entry", "Re-import data"])
      await expect.element(page.getByRole("button", { name })).toBeVisible();
    expect(page.getByTestId("cannot-change-note").elements()).toHaveLength(0);
  });

  it("hides the re-import button and says why when no connector is listed", async () => {
    await render(Page);
    await expect
      .element(
        page.getByText(
          "No connected source can re-import its past data with a changed timezone history."
        )
      )
      .toBeInTheDocument();
    expect(page.getByRole("button", { name: "Re-import data" }).elements()).toHaveLength(0);
  });

  it("shows how the last re-import ended when the page loads, with one line per connector", async () => {
    state.connectors = [
      { connectorId: "glooko", displayName: "Glooko" },
      { connectorId: "tandem", displayName: "Tandem Source" },
    ];
    state.startedAt = STARTED;
    state.outcomes = [
      { connectorId: "glooko", outcome: RecorrectOutcomeKind.Resynced },
      { connectorId: "tandem", outcome: RecorrectOutcomeKind.Failed },
    ];
    await render(Page);
    await expect
      .element(page.getByText(`Last re-import: ${formatDateTime(STARTED)}`))
      .toBeInTheDocument();
    await expect.element(page.getByText("Glooko: re-imported.")).toBeInTheDocument();
    await expect.element(page.getByText("Tandem Source: re-import failed.")).toBeInTheDocument();
    await expect.element(page.getByRole("button", { name: "Re-import data" })).toBeEnabled();
  });

  it("says nothing of a re-import when there was none", async () => {
    state.connectors = [{ connectorId: "glooko", displayName: "Glooko" }];
    await render(Page);
    await expect.element(page.getByRole("button", { name: "Re-import data" })).toBeEnabled();
    expect(page.getByText(/Last re-import/).elements()).toHaveLength(0);
  });

  it("follows a re-import that runs until it ends, and starts no other meanwhile", async () => {
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval"] });
    state.connectors = [
      { connectorId: "glooko", displayName: "Glooko" },
      { connectorId: "tandem", displayName: "Tandem Source" },
    ];
    state.startedAt = STARTED;
    state.isRunning = true;
    state.outcomes = [
      { connectorId: "glooko", outcome: RecorrectOutcomeKind.Running },
      { connectorId: "tandem", outcome: RecorrectOutcomeKind.Waiting },
    ];
    await render(Page);
    await expect.element(page.getByText(/It continues if you close this page/)).toBeInTheDocument();
    await expect
      .element(page.getByText("Glooko: the re-import is in progress."))
      .toBeInTheDocument();
    await expect.element(page.getByText("Tandem Source: not started yet.")).toBeInTheDocument();
    await expect.element(page.getByRole("button", { name: "Re-import data" })).toBeDisabled();

    state.isRunning = false;
    state.outcomes = state.outcomes.map((o) => ({ ...o, outcome: RecorrectOutcomeKind.Resynced }));
    vi.advanceTimersByTime(5_000);

    await expect.element(page.getByText("Glooko: re-imported.")).toBeInTheDocument();
    await expect.element(page.getByRole("button", { name: "Re-import data" })).toBeEnabled();
    const reads = state.reads;
    vi.advanceTimersByTime(20_000);
    expect(state.reads).toBe(reads);
  });

  it.each([
    { isRunning: true, rest: "When it ends, re-import the data again." },
    { isRunning: false, rest: "Re-import the data again to correct it." },
  ])(
    "says that the history changed after the re-import started (running: $isRunning)",
    async ({ isRunning, rest }) => {
      state.connectors = [{ connectorId: "glooko", displayName: "Glooko" }];
      Object.assign(state, { startedAt: STARTED, isRunning, historyChanged: true });
      await render(Page);
      await expect
        .element(page.getByText(/Your timezone history changed after this re-import started\./))
        .toHaveTextContent(`Your timezone history changed after this re-import started. ${rest}`);
    }
  );

  it.each([
    { why: "a reader who cannot write", permissions: ["therapy.read"], error: undefined },
    { why: "a refusal", permissions: ["therapy.readwrite"], error: { status: 403 } },
  ])("does not read the progress again for $why", async ({ permissions, error }) => {
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval"] });
    pageState.data = { effectivePermissions: permissions };
    Object.assign(state, { startedAt: STARTED, isRunning: true, progressError: error });
    await render(Page);
    await expect
      .element(page.getByRole("heading", { name: "Timezone history" }))
      .toBeInTheDocument();
    vi.advanceTimersByTime(20_000);
    expect(state.reads).toBe(0);
  });

  it("reads again after the progress could not be read", async () => {
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval"] });
    state.connectors = [{ connectorId: "glooko", displayName: "Glooko" }];
    state.progressError = new Error("boom");
    await render(Page);
    await expect
      .element(page.getByText("Could not load the result of the re-import."))
      .toBeInTheDocument();
    vi.advanceTimersByTime(5_000);
    expect(state.reads).toBe(1);
  });

  it("shows the progress of a re-import it starts", async () => {
    state.connectors = [{ connectorId: "glooko", displayName: "Glooko" }];
    state.recorrect.mockImplementation(() => {
      state.isRunning = true;
      state.startedAt = STARTED;
      state.outcomes = [{ connectorId: "glooko", outcome: RecorrectOutcomeKind.Waiting }];
    });
    await render(Page);
    await page.getByRole("button", { name: "Re-import data" }).click();
    await page.getByRole("button", { name: "Re-import", exact: true }).click();
    await expect.element(page.getByText("Glooko: not started yet.")).toBeInTheDocument();
    expect(state.recorrect).toHaveBeenCalledWith({});
  });

  it("says that a re-import did not start", async () => {
    state.connectors = [{ connectorId: "glooko", displayName: "Glooko" }];
    state.recorrect.mockRejectedValue(new Error());
    await render(Page);
    await page.getByRole("button", { name: "Re-import data" }).click();
    await page.getByRole("button", { name: "Re-import", exact: true }).click();
    await expect.element(page.getByText("The re-import did not start.")).toBeInTheDocument();
    await expect.element(page.getByRole("button", { name: "Re-import data" })).toBeEnabled();
  });

  it("names a single connector with a sentence that does not depend on the count", async () => {
    state.connectors = [{ connectorId: "glooko", displayName: "Glooko" }];
    await render(Page);
    await expect
      .element(page.getByText("These sources record times in local clock time: Glooko."))
      .toBeInTheDocument();
  });

  it("tells the person to finish setup for a connection that is not set up", async () => {
    state.connectors = [{ connectorId: "glooko", displayName: "Glooko" }];
    state.outcomes = [{ connectorId: "glooko", outcome: RecorrectOutcomeKind.NotSetUp }];
    state.startedAt = STARTED;
    await render(Page);
    await expect
      .element(page.getByText("Glooko: finish the setup of this connection, then try again."))
      .toBeInTheDocument();
  });

  it.each([
    {
      unreadBefore: "2025-03-04T05:06:00Z",
      rest: `It corrected only entries last changed in MyFitnessPal on or after ${formatDateTime("2025-03-04T05:06:00Z")}.`,
    },
    { unreadBefore: undefined, rest: "It corrected only the entries changed most recently." },
  ])(
    "says which entries a re-import that was cut short corrected ($unreadBefore)",
    async ({ unreadBefore, rest }) => {
      state.connectors = [{ connectorId: "myfitnesspal", displayName: "MyFitnessPal" }];
      state.outcomes = [
        { connectorId: "myfitnesspal", outcome: RecorrectOutcomeKind.CutShort, unreadBefore },
      ];
      state.startedAt = STARTED;
      await render(Page);
      await expect
        .element(
          page.getByText(
            `MyFitnessPal: the re-import did not reach all the stored entries. ${rest}`
          )
        )
        .toBeInTheDocument();
      expect(page.getByText("MyFitnessPal: re-imported.").elements()).toHaveLength(0);
    }
  );

  it.each([
    {
      outcome: RecorrectOutcomeKind.Resynced,
      unreadable: 1,
      text: "MyFitnessPal: re-imported. Nocturne could not read 1 record. If Nocturne already has a copy of it, the time of that copy did not change.",
    },
    {
      outcome: RecorrectOutcomeKind.CutShort,
      unreadable: 3,
      text: "MyFitnessPal: the re-import did not reach all the stored entries. It corrected only the entries changed most recently. Nocturne could not read 3 records. If Nocturne already has a copy of a record, the time of that copy did not change.",
    },
    {
      outcome: RecorrectOutcomeKind.Resynced,
      unreadable: 0,
      text: "MyFitnessPal: re-imported.",
    },
    {
      outcome: RecorrectOutcomeKind.Failed,
      unreadable: 3,
      text: "MyFitnessPal: re-import failed.",
    },
    {
      outcome: RecorrectOutcomeKind.Resynced,
      unreadableDoses: 1,
      text: "MyFitnessPal: re-imported. Nocturne could not read 1 dose. If Nocturne already has a copy of it, the time of that copy did not change.",
    },
    {
      outcome: RecorrectOutcomeKind.CutShort,
      unreadable: 1,
      unreadableDoses: 2,
      text: "MyFitnessPal: the re-import did not reach all the stored entries. It corrected only the entries changed most recently. Nocturne could not read 1 record. If Nocturne already has a copy of it, the time of that copy did not change. Nocturne could not read 2 doses. If Nocturne already has a copy of a dose, the time of that copy did not change.",
    },
    {
      outcome: RecorrectOutcomeKind.Failed,
      unreadableDoses: 3,
      text: "MyFitnessPal: re-import failed.",
    },
  ])(
    "says how many records and doses could not be read ($outcome, $unreadable, $unreadableDoses)",
    async ({ outcome, unreadable, unreadableDoses, text }) => {
      state.connectors = [{ connectorId: "myfitnesspal", displayName: "MyFitnessPal" }];
      state.outcomes = [{ connectorId: "myfitnesspal", outcome, unreadable, unreadableDoses }];
      state.startedAt = STARTED;
      await render(Page);
      await expect
        .element(page.getByRole("listitem").filter({ hasText: "MyFitnessPal:" }))
        .toHaveTextContent(text);
    }
  );

  it("says before a re-import where each source starts that does not cover all its data", async () => {
    state.connectors = [
      { connectorId: "glooko", displayName: "Glooko", leavesDataBefore: "2025-06-17T12:00:00Z" },
      { connectorId: "myfitnesspal", displayName: "MyFitnessPal" },
      {
        connectorId: "tandem",
        displayName: "Tandem Source",
        leavesDataBefore: "2026-06-23T12:00:00Z",
      },
    ];
    await render(Page);
    await page.getByRole("button", { name: "Re-import data" }).click();
    const dialog = page.getByRole("alertdialog", { name: "Re-import data?" });
    await expect
      .element(dialog.getByText("Stored data is corrected in place and is not duplicated."))
      .toBeInTheDocument();
    for (const [name, start] of [
      ["Glooko", "2025-06-17T12:00:00Z"],
      ["Tandem Source", "2026-06-23T12:00:00Z"],
    ])
      await expect
        .element(
          dialog.getByText(
            `${name}: the re-import starts at about ${formatMediumDate(start)}. Data from before then is not changed.`,
            { exact: true }
          )
        )
        .toBeInTheDocument();
    expect(dialog.getByText(/^MyFitnessPal:/).elements()).toHaveLength(0);
  });

  it("shows neither the no-source text nor the button while the sources load", async () => {
    state.query = () => pendingQuery();
    await render(Page);
    await expect.element(page.getByText("Loading the connected sources.")).toBeInTheDocument();
    expect(page.getByText(/No connected source can re-import/).elements()).toHaveLength(0);
    expect(page.getByRole("button", { name: "Re-import data" }).elements()).toHaveLength(0);
  });

  it("shows the failure and a retry when the sources fail to load", async () => {
    state.query = () => remoteQueryError(new Error("boom"));
    await render(Page);
    await expect.element(page.getByRole("button", { name: "Try again" })).toBeInTheDocument();
    expect(page.getByText(/No connected source can re-import/).elements()).toHaveLength(0);
    expect(page.getByRole("button", { name: "Re-import data" }).elements()).toHaveLength(0);
  });
});

describe("a list that is not read", () => {
  afterEach(() => {
    state.unread = undefined;
  });

  it("does not say that it is empty while it loads", async () => {
    state.unread = pendingQuery();
    await render(Page);

    await expect.element(page.getByRole("status", { name: "Loading" })).toBeVisible();
    expect(page.getByText("No entries yet").elements()).toHaveLength(0);
  });

  it("says that it could not be read after a failure", async () => {
    state.unread = remoteQueryError(new Error("no answer"));
    await render(Page);

    await expect.element(page.getByText(/Could not load the timezone history/)).toBeVisible();
    expect(page.getByText("No entries yet").elements()).toHaveLength(0);
  });
});
