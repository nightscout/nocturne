import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, beforeEach, vi } from "vitest";
import { RecorrectOutcomeKind } from "#lib/api/index.js";

const state = vi.hoisted(() => ({
  connectors: [] as { connectorId: string; displayName: string }[],
  outcomes: [] as { connectorId: string; outcome: RecorrectOutcomeKind }[],
  recorrect: vi.fn(),
  query: undefined as unknown,
}));

vi.mock("#lib/api/generated/timezoneTimelines.generated.remote.js", async () => {
  const { remoteQuery, remoteCommand } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getTimeline: () => remoteQuery(() => []),
    getConnectors: () =>
      (state.query as (() => unknown) | undefined)?.() ?? remoteQuery(() => state.connectors),
    upsert: remoteCommand(() => ({})),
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
    state.connectors = [];
    state.outcomes = [];
    state.query = undefined;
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
      .element(page.getByText(/Re-import recent Glooko and Tandem Source\s+data/))
      .toBeInTheDocument();
    await expect
      .element(page.getByRole("button", { name: "Re-import recent data" }))
      .toBeInTheDocument();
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
    expect(page.getByRole("button", { name: "Re-import recent data" }).elements()).toHaveLength(0);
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
    await page.getByRole("button", { name: "Re-import recent data" }).click();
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
    await page.getByRole("button", { name: "Re-import recent data" }).click();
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
    await page.getByRole("button", { name: "Re-import recent data" }).click();
    await page.getByRole("button", { name: "Re-import", exact: true }).click();
    await expect
      .element(page.getByText("Glooko: finish the setup of this connection, then try again."))
      .toBeInTheDocument();
  });

  it("shows neither the no-source text nor the button while the sources load", async () => {
    const { pendingQuery } = await import("#lib/test-stubs/remote-resource.js");
    state.query = () => pendingQuery();
    await render(Page);
    await expect.element(page.getByText("Loading the connected sources.")).toBeInTheDocument();
    expect(page.getByText(/No connected source can re-import/).elements()).toHaveLength(0);
    expect(page.getByRole("button", { name: "Re-import recent data" }).elements()).toHaveLength(0);
  });

  it("shows the failure and a retry when the sources fail to load", async () => {
    const { remoteQueryError } = await import("#lib/test-stubs/remote-resource.js");
    state.query = () => remoteQueryError(new Error("boom"));
    await render(Page);
    await expect.element(page.getByRole("button", { name: "Try again" })).toBeInTheDocument();
    expect(page.getByText(/No connected source can re-import/).elements()).toHaveLength(0);
    expect(page.getByRole("button", { name: "Re-import recent data" }).elements()).toHaveLength(0);
  });
});
