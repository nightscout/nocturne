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
  }[],
  recorrect: vi.fn(),
  query: undefined as unknown,
  unread: undefined as unknown,
  timeline: [] as { id: string; timezone: string; effectiveFrom: string }[],
  question: null as { entryId: string; isGuess: boolean; choices: string[] } | null,
  upsert: vi.fn(),
}));

vi.mock("#lib/api/generated/timezoneTimelines.generated.remote.js", async () => {
  const { remoteQuery, remoteCommand } = await import("#lib/test-stubs/remote-resource.js");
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
    recorrect: remoteCommand((arg) => {
      state.recorrect(arg);
      return state.outcomes;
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
    state.recorrect.mockClear();
  });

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

  it("shows one outcome line per connector after a re-import", async () => {
    state.connectors = [
      { connectorId: "glooko", displayName: "Glooko" },
      { connectorId: "tandem", displayName: "Tandem Source" },
    ];
    state.outcomes = [
      { connectorId: "glooko", outcome: RecorrectOutcomeKind.Resynced },
      { connectorId: "tandem", outcome: RecorrectOutcomeKind.AlreadyRunning },
    ];
    await render(Page);
    await page.getByRole("button", { name: "Re-import data" }).click();
    await page.getByRole("button", { name: "Re-import", exact: true }).click();
    await expect.element(page.getByText("Glooko: re-imported.")).toBeInTheDocument();
    await expect
      .element(page.getByText("Tandem Source: a sync is already running. Try again when it ends."))
      .toBeInTheDocument();
    expect(state.recorrect).toHaveBeenCalledWith({});
  });

  it("shows a failed outcome", async () => {
    state.connectors = [{ connectorId: "glooko", displayName: "Glooko" }];
    state.outcomes = [{ connectorId: "glooko", outcome: RecorrectOutcomeKind.Failed }];
    await render(Page);
    await page.getByRole("button", { name: "Re-import data" }).click();
    await page.getByRole("button", { name: "Re-import", exact: true }).click();
    await expect.element(page.getByText("Glooko: re-import failed.")).toBeInTheDocument();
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
    await render(Page);
    await page.getByRole("button", { name: "Re-import data" }).click();
    await page.getByRole("button", { name: "Re-import", exact: true }).click();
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
      await render(Page);
      await page.getByRole("button", { name: "Re-import data" }).click();
      await page.getByRole("button", { name: "Re-import", exact: true }).click();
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
  ])(
    "says how many records could not be read ($outcome, $unreadable)",
    async ({ outcome, unreadable, text }) => {
      state.connectors = [{ connectorId: "myfitnesspal", displayName: "MyFitnessPal" }];
      state.outcomes = [{ connectorId: "myfitnesspal", outcome, unreadable }];
      await render(Page);
      await page.getByRole("button", { name: "Re-import data" }).click();
      await page.getByRole("button", { name: "Re-import", exact: true }).click();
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
    const { pendingQuery } = await import("#lib/test-stubs/remote-resource.js");
    state.query = () => pendingQuery();
    await render(Page);
    await expect.element(page.getByText("Loading the connected sources.")).toBeInTheDocument();
    expect(page.getByText(/No connected source can re-import/).elements()).toHaveLength(0);
    expect(page.getByRole("button", { name: "Re-import data" }).elements()).toHaveLength(0);
  });

  it("shows the failure and a retry when the sources fail to load", async () => {
    const { remoteQueryError } = await import("#lib/test-stubs/remote-resource.js");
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
