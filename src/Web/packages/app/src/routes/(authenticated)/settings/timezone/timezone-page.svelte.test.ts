import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, beforeEach, vi } from "vitest";
import { RecorrectOutcomeKind } from "#lib/api/index.js";

const state = vi.hoisted(() => ({
  connectors: [] as { connectorId: string; displayName: string }[],
  outcomes: [] as { connectorId: string; outcome: number }[],
  recorrect: vi.fn(),
}));

vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<typeof import("$app/navigation")>()),
}));
vi.mock("#lib/api/generated/timezoneTimelines.generated.remote.js", async () => {
  const { remoteQuery, remoteCommand } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getTimeline: () => remoteQuery(() => []),
    getConnectors: () => remoteQuery(() => state.connectors),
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
    state.recorrect.mockClear();
  });

  it("names every listed connector in the intro and the card", async () => {
    state.connectors = [
      { connectorId: "glooko", displayName: "Glooko" },
      { connectorId: "tandem", displayName: "Tandem Source" },
    ];
    render(Page);
    await expect
      .element(page.getByText("Glooko and Tandem Source record times in local clock time."))
      .toBeInTheDocument();
    await expect
      .element(page.getByText(/Re-import recent Glooko and Tandem Source\s+data/))
      .toBeInTheDocument();
    await expect
      .element(page.getByRole("button", { name: "Re-import recent data" }))
      .toBeInTheDocument();
  });

  it("hides the re-import button and says why when no connector is listed", async () => {
    render(Page);
    await expect.element(page.getByText(/No connected source needs this/)).toBeInTheDocument();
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
    render(Page);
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
    render(Page);
    await page.getByRole("button", { name: "Re-import recent data" }).click();
    await page.getByRole("button", { name: "Re-import", exact: true }).click();
    await expect.element(page.getByText("Glooko: re-import failed.")).toBeInTheDocument();
  });
});
