import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi, type MockInstance } from "vitest";
import { toast } from "svelte-sonner";
import { flushSync } from "svelte";
import type { RealtimeStore } from "#lib/stores/realtime-store.svelte.js";
import { page as pageState } from "$app/state";
import {
  CompletionReason,
  TrackerCategory,
  TrackerMode,
  type TrackerDefinitionDto,
  type TrackerInstanceDto,
  type TrackerPresetDto,
  type TrackerReplacementDto,
} from "#lib/api/index.js";
import { remoteCommand, remoteForm, remoteQuery } from "#lib/test-stubs/remote-resource.js";

const definitions: TrackerDefinitionDto[] = [
  { id: "pod", name: "Pod" },
  { id: "sensor", name: "Sensor" },
  { id: "battery", name: "Battery" },
  {
    id: "left",
    name: "Upper arm",
    category: TrackerCategory.Sensor,
    mode: TrackerMode.Duration,
  },
  {
    id: "right",
    name: "Lower arm",
    category: TrackerCategory.Sensor,
    mode: TrackerMode.Duration,
  },
  { id: "visit", name: "Clinic visit", category: TrackerCategory.Sensor, mode: TrackerMode.Event },
];
const active: TrackerInstanceDto[] = [
  { id: "a1", definitionId: "pod", definitionName: "Pod active", isActive: true },
  { id: "a2", definitionId: "sensor", definitionName: "Sensor active", isActive: true },
];
const history: TrackerInstanceDto[] = [
  { id: "h1", definitionId: "pod", definitionName: "Pod history" },
  { id: "h2", definitionId: "sensor", definitionName: "Sensor history" },
  {
    id: "h3",
    definitionId: "left",
    definitionName: "Left history",
    category: TrackerCategory.Sensor,
    isActive: false,
    startedAt: "2026-09-20T08:00:00Z",
    completedAt: "2026-09-29T08:00:00.123456Z",
    startNotes: "lot 7",
    completionNotes: "error",
  },
];
const presets: TrackerPresetDto[] = [
  { id: "p1", definitionId: "pod", name: "Pod preset" },
  { id: "p2", definitionId: "sensor", name: "Sensor preset" },
  { id: "p3", definitionId: "right", name: "Right arm", defaultStartNotes: "right arm" },
];

const server = vi.hoisted(() => ({
  deleteAnswer: (): Promise<unknown> => Promise.resolve(),
  refresh: undefined as MockInstance | undefined,
  refreshDefinitions: undefined as MockInstance | undefined,
  refreshActive: undefined as MockInstance | undefined,
  replacement: (): TrackerReplacementDto => ({}),
  asked: [] as unknown[],
  applied: [] as unknown[],
  started: [] as unknown[],
  corrected: [] as unknown[],
}));

vi.mock("#lib/api/generated/trackers.generated.remote.js", () => ({
  getDefinitions: () => {
    const query = remoteQuery(() => definitions, { refresh: () => {} });
    server.refreshDefinitions = vi.spyOn(query, "refresh");
    return query;
  },
  getActiveInstances: () => {
    const query = remoteQuery(() => active);
    server.refreshActive = vi.spyOn(query, "refresh");
    return query;
  },
  getReplacement: (asked: unknown) => {
    server.asked.push(asked);
    return remoteQuery(() => server.replacement());
  },
  correctInstance: remoteCommand((request) => server.corrected.push(request)),
  getInstanceHistory: () => {
    const query = remoteQuery(() => history);
    server.refresh = vi.spyOn(query, "refresh");
    return query;
  },
  getPresets: () => remoteQuery(() => presets),
  getEndEventTypes: () => remoteQuery(() => []),
  getTriggerEventTypes: () => remoteQuery(() => []),
  getDeviceEventTypes: () => remoteQuery(() => []),
  updateDefinition: remoteForm(),
  deleteDefinition: remoteCommand(() => server.deleteAnswer()),
  deleteInstance: remoteCommand(() => Promise.resolve()),
  deletePreset: remoteCommand(() => Promise.resolve()),
  applyPreset: remoteCommand((request) => server.applied.push(request)),
  createPreset: remoteCommand(() => Promise.resolve()),
  startInstance: remoteCommand((request) => server.started.push(request)),
  completeInstance: remoteCommand(() => Promise.resolve()),
}));

vi.mock("@nocturne/coach", () => ({ coachmark: () => () => {} }));

import Harness from "#lib/stores/RealtimePageHarness.test.svelte";
import WithTooltipProvider from "#lib/test-stubs/WithTooltipProvider.test-stub.svelte";
import TrackersPage from "./+page.svelte";

const tab = (name: string) => page.getByRole("tab", { name });

async function deletePod() {
  await tab("Definitions").click();
  await page.getByRole("button", { name: "Delete Pod" }).click();
  await page.getByRole("button", { name: "Delete", exact: true }).click();
  await vi.waitFor(() =>
    expect(page.getByRole("button", { name: "Delete Pod" }).elements()).toHaveLength(0)
  );
}

describe("trackers settings page", () => {
  beforeEach(() => {
    vi.restoreAllMocks();
    pageState.data = { user: { id: "u" }, effectivePermissions: ["*"] };
    pageState.state = {};
    server.deleteAnswer = () => Promise.resolve();
    server.replacement = () => ({});
    server.asked = [];
    server.applied = [];
    server.started = [];
    server.corrected = [];
  });

  /** The server's answer when a sensor started before it runs. */
  const runningSensor = (): TrackerReplacementDto => ({
    run: {
      id: "a2",
      definitionName: "Sensor active",
      category: TrackerCategory.Sensor,
      startedAt: "2026-09-20T08:00:00Z",
    },
    reason: CompletionReason.ReplacedEarly,
  });

  async function pickReason(name: string) {
    await page.getByRole("button", { name: /^Completion reason for/ }).click();
    await page.getByRole("option", { name, exact: true }).click();
  }

  async function apply(preset: string) {
    await tab("Presets").click();
    const row = presets.findIndex((p) => p.name === preset);
    await page.getByRole("button", { name: "Apply" }).nth(row).click();
  }

  it("reads the definitions again when the person returns from another tab", async () => {
    await render(TrackersPage, {});
    expect(server.refreshDefinitions).not.toHaveBeenCalled();

    document.dispatchEvent(new Event("visibilitychange"));

    expect(server.refreshDefinitions).toHaveBeenCalledOnce();
  });

  it("clears the note of an open editor when its alert was turned on in another tab", async () => {
    const [first] = definitions;
    const threshold = { id: "t1", hours: 24, alertIsOff: true };
    definitions[0] = { ...first, notificationThresholds: [threshold] };
    try {
      await render(WithTooltipProvider, { component: TrackersPage });
      await tab("Definitions").click();
      await page.getByTestId("tracker-definition-edit").first().click();
      const note = page.getByText("The alert for this threshold is off.");
      await expect.element(note).toBeVisible();
      await page.getByLabelText("Name").fill("Pod, left arm");

      definitions[0] = { ...first, notificationThresholds: [{ ...threshold, alertIsOff: false }] };
      document.dispatchEvent(new Event("visibilitychange"));

      await expect.element(note).not.toBeInTheDocument();
      await expect.element(page.getByLabelText("Name")).toHaveValue("Pod, left arm");
    } finally {
      definitions[0] = first;
    }
  });

  it.each<[string, TrackerDefinitionDto, number]>([
    ["a threshold's alert is off", { notificationThresholds: [{ alertIsOff: true }] }, 1],
    ["the low reservoir alert is off", { lowReservoirAlertIsOff: true }, 1],
    ["every alert is on", { notificationThresholds: [{ alertIsOff: false }] }, 0],
  ])("marks a definition when %s", async (_, alerts, marks) => {
    const [first] = definitions;
    definitions[0] = { ...first, ...alerts };
    try {
      await render(TrackersPage, {});
      await tab("Definitions").click();
      await expect.element(page.getByRole("button", { name: "Delete Pod" })).toBeVisible();
      expect(page.getByText("Alert off", { exact: true }).elements()).toHaveLength(marks);
    } finally {
      definitions[0] = first;
    }
  });

  it("applies a preset that replaces no run without a prompt", async () => {
    await render(TrackersPage, {});

    await apply("Sensor preset");

    await vi.waitFor(() => expect(server.applied).toEqual([{ id: "p2", request: undefined }]));
    expect(page.getByRole("dialog").elements()).toHaveLength(0);
  });

  it("asks for the reason of the run a preset replaces, and sends the one chosen", async () => {
    server.replacement = runningSensor;
    await render(TrackersPage, {});

    await apply("Sensor preset");
    const dialog = page.getByRole("dialog", { name: "Apply Sensor preset" });
    await expect.element(dialog).toMatchTextContent("Replaced early");
    expect(server.applied).toEqual([]);
    await pickReason("Failed");
    await dialog.getByRole("button", { name: "Apply" }).click();

    await vi.waitFor(() =>
      expect(server.applied).toEqual([
        {
          id: "p2",
          request: { replacedRun: { instanceId: "a2", reason: CompletionReason.Failed } },
        },
      ])
    );
  });

  it("leaves the reason to the server when the prompt is not changed", async () => {
    server.replacement = runningSensor;
    await render(TrackersPage, {});

    await apply("Sensor preset");
    await page.getByRole("dialog").getByRole("button", { name: "Apply" }).click();

    await vi.waitFor(() => expect(server.applied).toEqual([{ id: "p2", request: undefined }]));
  });

  it("applies nothing when the prompt is canceled", async () => {
    server.replacement = runningSensor;
    await render(TrackersPage, {});

    await apply("Sensor preset");
    await page.getByRole("dialog").getByRole("button", { name: "Cancel" }).click();

    await expect.element(page.getByRole("dialog")).not.toBeInTheDocument();
    expect(server.applied).toEqual([]);
  });

  async function openStart(name: string) {
    await page.getByRole("button", { name: "Start tracker" }).click();
    await page.getByRole("menuitem", { name, exact: true }).click();
  }

  it("offers the same choice in the start dialog", async () => {
    server.replacement = runningSensor;
    await render(TrackersPage, {});

    await openStart("Upper arm");
    await expect.element(page.getByTestId("replaced-reason")).toMatchTextContent("Replaced early");
    await pickReason("Fell off");
    await page.getByLabelText("Start time").fill("2026-10-01T09:30");
    await vi.waitFor(() =>
      expect(server.asked.at(-1)).toEqual({
        id: "left",
        startedAt: new Date("2026-10-01T09:30").toISOString(),
      })
    );
    await page.getByRole("button", { name: "Start", exact: true }).click();

    await vi.waitFor(() =>
      expect(server.started).toEqual([
        expect.objectContaining({
          definitionId: "left",
          replacedRun: { instanceId: "a2", reason: CompletionReason.FellOff },
        }),
      ])
    );
  });

  it.each([
    ["Upper arm", "Start", () => ({})],
    ["Clinic visit", "Schedule", runningSensor],
  ])("starts %s with no question about a run", async (name, button, replacement) => {
    server.replacement = replacement;
    await render(TrackersPage, {});

    await openStart(name);
    await expect.element(page.getByRole("dialog")).toBeVisible();
    expect(page.getByTestId("replaced-reason").elements()).toHaveLength(0);
    await page.getByRole("button", { name: button, exact: true }).click();

    await vi.waitFor(() => expect(server.started).toHaveLength(1));
    expect(server.started[0]).toMatchObject({ replacedRun: undefined });
  });

  it("corrects a completed run from the history with a preset of the same kind", async () => {
    await render(TrackersPage, {});
    await tab("History").click();
    await expect.element(page.getByTestId("tracker-history")).toMatchTextContent("lot 7");

    await page.getByRole("button", { name: "Edit Left history" }).click();
    await page.getByRole("button", { name: "Tracker", exact: true }).click();
    expect(
      page
        .getByRole("option")
        .elements()
        .map((o) => o.textContent.trim())
    ).toEqual(["Upper arm", "Lower arm"]);
    await page.getByRole("option", { name: "Upper arm" }).click();
    await expect.element(page.getByRole("option")).not.toBeInTheDocument();
    await page.getByRole("button", { name: "Preset (optional)" }).click();
    await expect.element(page.getByRole("option", { name: "Right arm" })).toBeVisible();
    expect(page.getByRole("option").elements()).toHaveLength(1);
    await page.getByRole("option", { name: "Right arm" }).click();
    await page.getByRole("button", { name: "Save" }).click();

    await vi.waitFor(() =>
      expect(server.corrected).toEqual([
        {
          id: "h3",
          request: {
            definitionId: "right",
            completedAt: "2026-09-29T08:00:00.123456Z",
            startNotes: "right arm",
            completionNotes: "error",
          },
        },
      ])
    );
    await expect.element(page.getByRole("dialog")).not.toBeInTheDocument();
  });

  it("applies a preset once when it is pressed twice", async () => {
    await render(TrackersPage, {});
    await tab("Presets").click();
    const button = page.getByRole("button", { name: "Apply" }).nth(1).element();

    button.dispatchEvent(new MouseEvent("click", { bubbles: true }));
    button.dispatchEvent(new MouseEvent("click", { bubbles: true }));

    await vi.waitFor(() => expect(server.applied).toHaveLength(1));
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(server.applied).toHaveLength(1);
  });

  it("offers only the start notes on an active run", async () => {
    await render(TrackersPage, {});

    await page.getByRole("button", { name: "Edit Pod active" }).click();

    await expect.element(page.getByLabelText("Start notes (optional)")).toBeVisible();
    expect(page.getByLabelText("Completion notes (optional)").elements()).toHaveLength(0);
    expect(page.getByRole("button", { name: "Tracker", exact: true }).elements()).toHaveLength(0);
  });

  it("re-reads the active trackers when a tracker event changes them", async () => {
    let store!: RealtimeStore;
    await render(Harness, {
      Page: TrackersPage,
      onstore: (s: RealtimeStore) => {
        store = s;
        s.trackerActiveRevision = 0;
      },
    });
    await expect.element(page.getByText("Pod active")).toBeVisible();

    store.trackerActiveRevision++;
    flushSync();

    await vi.waitFor(() => expect(server.refreshActive).toHaveBeenCalledOnce());
    expect(server.refresh).not.toHaveBeenCalled();
  });

  it("takes a deleted definition's instances, history and presets off the page before the server answers", async () => {
    server.deleteAnswer = () => new Promise(() => {});
    await render(TrackersPage, {});
    await expect.element(page.getByText("Pod active")).toBeVisible();

    await deletePod();

    await expect.element(page.getByRole("button", { name: "Delete Sensor" })).toBeVisible();
    await tab("Active").click();
    await expect.element(page.getByText("Sensor active")).toBeVisible();
    expect(page.getByText("Pod active").elements()).toHaveLength(0);
    await tab("History").click();
    await expect.element(page.getByText("Sensor history")).toBeVisible();
    expect(page.getByText("Pod history").elements()).toHaveLength(0);
    await tab("Presets").click();
    await expect.element(page.getByText("Sensor preset")).toBeVisible();
    expect(page.getByText("Pod preset").elements()).toHaveLength(0);
  });

  it("re-reads the history when a tracker completes", async () => {
    let store!: RealtimeStore;
    await render(Harness, {
      Page: TrackersPage,
      onstore: (s: RealtimeStore) => {
        store = s;
        s.trackerHistoryRevision = 0;
      },
    });
    await expect.element(page.getByText("Pod active")).toBeVisible();
    expect(server.refresh).not.toHaveBeenCalled();

    store.trackerHistoryRevision++;
    flushSync();

    await vi.waitFor(() => expect(server.refresh).toHaveBeenCalledOnce());
  });

  it("puts the definition and what went with it back when the server refuses", async () => {
    const error = vi.spyOn(toast, "error");
    let refuse!: (err: unknown) => void;
    server.deleteAnswer = () => new Promise((_, reject) => (refuse = reject));
    await render(TrackersPage, {});
    await expect.element(page.getByText("Pod active")).toBeVisible();

    await deletePod();
    refuse(Object.assign(new Error("boom"), { status: 500 }));

    await expect.element(page.getByRole("button", { name: "Delete Pod" })).toBeVisible();
    await tab("Presets").click();
    await expect.element(page.getByText("Pod preset")).toBeVisible();
    expect(error).toHaveBeenCalledOnce();
  });

  it("asks when the tracker the wizard created started", async () => {
    pageState.state = { startTrackerId: "battery" };
    await render(TrackersPage, {});

    await expect.element(page.getByRole("dialog")).toMatchTextContent("Battery");
    await expect.element(tab("Definitions")).toHaveAttribute("data-state", "active");
  });

  it("does not ask again for a tracker that runs", async () => {
    pageState.state = { startTrackerId: "sensor" };
    await render(TrackersPage, {});

    await expect.element(page.getByText("Sensor active")).toBeVisible();
    expect(page.getByRole("dialog").elements()).toHaveLength(0);
  });
});
