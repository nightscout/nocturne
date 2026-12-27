import { remoteQuery, remoteQueryError } from "#lib/test-stubs/remote-resource.js";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, describe, expect, it, vi } from "vitest";

const { getChartData } = vi.hoisted(() => ({
  getChartData: vi.fn((_window: { startTime: number; endTime: number }) => null as unknown),
}));

vi.mock("#lib/api/chart-data.remote.js", () => ({ getChartData }));
vi.mock("#lib/api/predictions.remote.js", () => ({
  getPredictions: vi.fn(() => remoteQuery(() => null)),
  getPredictionStatus: vi.fn(() => remoteQuery(() => ({ available: false }))),
}));

import { transformChartData } from "@nocturne/charts/core";
import {
  AlertConditionType,
  AlertReplayEventKind,
  AlertRuleSeverity,
  type AlertReplayResult,
  type AlertRuleResponse,
} from "@nocturne/api-client";
import Harness from "./ReplayViewHarness.test.svelte";
import { defaultPayload, nodeFromApi } from "./types";

function transformed() {
  return transformChartData({
    maxBasalRate: 1,
    minIob: 0,
    maxIob: 2,
    maxCob: 20,
    thresholds: { low: 70, high: 180, veryLow: 54, veryHigh: 250 },
  });
}

const HOUR = 60 * 60 * 1000;
const start = Date.UTC(2026, 9, 19);

function window(offsetHours: number): AlertReplayResult {
  return {
    windowStart: new Date(start + offsetHours * HOUR).toISOString(),
    windowEnd: new Date(start + (offsetHours + 6) * HOUR).toISOString(),
    events: [],
  };
}

let consoleError: ReturnType<typeof vi.spyOn> | undefined;

afterEach(() => {
  consoleError?.mockRestore();
  consoleError = undefined;
});

describe("ReplayView events", () => {
  it.each([
    [AlertReplayEventKind.Fired, "Warning", "lucide-bell"],
    [AlertReplayEventKind.SuppressedByDnd, "DND", "lucide-bell-off"],
    [AlertReplayEventKind.Superseded, "Silent", "lucide-bell-off"],
  ])("lists an alert at the start of the window: %s as %s", async (kind, label, icon) => {
    getChartData.mockReturnValue(remoteQuery(() => transformed()));

    await render(Harness, {
      props: {
        result: {
          ...window(0),
          events: [
            {
              at: new Date(start).toISOString(),
              ruleId: "R1",
              ruleName: "Night low",
              severity: AlertRuleSeverity.Warning,
              kind,
            },
          ],
        },
      },
    });

    const list = page.getByTestId("replay-events");
    await expect.element(list).toMatchTextContent("Night low");
    await expect.element(list.getByText(label, { exact: true })).toBeVisible();
    expect(list.element().querySelector("svg")?.classList.contains(icon)).toBe(true);
  });
});

describe("ReplayView rules", () => {
  it("shows the edited conditions on the edited rule only", async () => {
    getChartData.mockReturnValue(remoteQuery(() => transformed()));
    const saved = (id: string, name: string): AlertRuleResponse => ({
      id,
      name,
      conditionType: AlertConditionType.Threshold,
      conditionParams: { operator: "<", value: 70 },
    });

    await render(Harness, {
      props: {
        result: window(0),
        rules: [saved("R1", "Night low"), saved("R2", "Day low")],
        editingRuleId: "R1",
        editingTree: nodeFromApi("threshold", { operator: "<", value: 60 })!,
        fixedRules: true,
      },
    });

    const conditions = page.getByTestId("rule-leaf");
    await expect.element(conditions.first()).toMatchTextContent("Glucose below 60 mg/dL");
    await expect.element(conditions.nth(1)).toMatchTextContent("Glucose below 70 mg/dL");
  });
});

describe("ReplayView truths", () => {
  const low = { type: "threshold", threshold: { operator: "<", value: 70 } };
  const high = { type: "threshold", threshold: { operator: ">", value: 250 } };
  const all = (...conditions: unknown[]) => ({ operator: "and", conditions });
  const truths = (...values: boolean[]) =>
    values.map((value, nodeId) => ({ nodeId, points: [{ atMs: start, value }] }));
  const shown = () =>
    Array.from(document.querySelectorAll('[data-testid^="rule-"][data-truth]'), (el) =>
      el.getAttribute("data-truth")
    );

  it("reads each condition of the edited rule as it was sent, without the groups left empty", async () => {
    getChartData.mockReturnValue(remoteQuery(() => transformed()));
    const empty = { type: "composite", composite: all() };

    await render(Harness, {
      props: {
        result: { ...window(0), truthsByRule: { R1: truths(false, true, false) } },
        rules: [{ id: "R1", name: "Night low", conditionType: AlertConditionType.Threshold }],
        editingRuleId: "R1",
        editingTree: nodeFromApi("composite", all(empty, low, high))!,
        fixedRules: true,
      },
    });

    await expect.poll(shown).toEqual(["false", "true", "false"]);
  });

  it("reads the edited rule with one condition as that condition, which is how it is sent", async () => {
    getChartData.mockReturnValue(remoteQuery(() => transformed()));

    await render(Harness, {
      props: {
        result: { ...window(0), truthsByRule: { R1: truths(true) } },
        rules: [{ id: "R1", name: "Night low", conditionType: AlertConditionType.Threshold }],
        editingRuleId: "R1",
        editingTree: nodeFromApi("composite", all(low))!,
        fixedRules: true,
      },
    });

    await expect.poll(shown).toEqual(["true", "true"]);
  });

  it("reads an edited rule with a count of readings and leaves the editor's tree alone", async () => {
    getChartData.mockReturnValue(remoteQuery(() => transformed()));
    const count = defaultPayload("glucose_count");

    await render(Harness, {
      props: {
        result: { ...window(0), truthsByRule: { R1: truths(false, true, false) } },
        rules: [{ id: "R1", name: "Night low", conditionType: AlertConditionType.Threshold }],
        editingRuleId: "R1",
        editingTree: nodeFromApi("composite", all(low, count))!,
        fixedRules: true,
      },
    });

    await expect.poll(shown).toEqual(["false", "true", "false"]);
  });

  it("reads a saved rule with one condition in a group as it is stored", async () => {
    getChartData.mockReturnValue(remoteQuery(() => transformed()));

    await render(Harness, {
      props: {
        result: { ...window(0), truthsByRule: { R1: truths(false, true) } },
        rules: [
          {
            id: "R1",
            name: "Night low",
            conditionType: AlertConditionType.Composite,
            conditionParams: all(low),
          },
        ],
        fixedRules: true,
      },
    });

    await expect.poll(shown).toEqual(["false", "true"]);
  });
});

describe("ReplayView chart", () => {
  it("starts playing once the chart has its data", async () => {
    getChartData.mockReturnValue(remoteQuery(() => transformed()));

    await render(Harness, { props: { result: window(0) } });

    await expect
      .element(page.getByRole("button", { name: "Pause", exact: true }))
      .toBeInTheDocument();
  });

  it("shows the chart's error and plays nothing when the read fails", async () => {
    consoleError = vi.spyOn(console, "error").mockImplementation(() => {});
    getChartData.mockReturnValue(remoteQueryError(new Error("offline")));

    await render(Harness, { props: { result: window(0) } });

    await expect
      .element(page.getByRole("alert"))
      .toMatchTextContent("The chart data could not be loaded.");
    await expect
      .element(page.getByRole("button", { name: "Play", exact: true }))
      .toBeInTheDocument();
    await expect
      .element(page.getByRole("button", { name: "Pause", exact: true }))
      .not.toBeInTheDocument();
  });

  it("reads the new window, with no error, when the window changes", async () => {
    consoleError = vi.spyOn(console, "error").mockImplementation(() => {});
    getChartData.mockReset();
    getChartData.mockReturnValue(remoteQuery(() => transformed()));
    const { rerender } = await render(Harness, { props: { result: window(0) } });
    await expect
      .element(page.getByRole("button", { name: "Pause", exact: true }))
      .toBeInTheDocument();

    await rerender({ result: window(12) });

    await vi.waitFor(() =>
      expect(getChartData.mock.calls.at(-1)?.[0].startTime).toBe(start + 12 * HOUR)
    );
    await expect
      .element(page.getByRole("button", { name: "Pause", exact: true }))
      .toBeInTheDocument();
    expect(consoleError).not.toHaveBeenCalled();
  });

  it("rewinds to the start and shows the error when a later window fails after one played", async () => {
    consoleError = vi.spyOn(console, "error").mockImplementation(() => {});
    getChartData.mockReset();
    getChartData.mockImplementation(({ startTime }: { startTime: number }) =>
      startTime === start
        ? remoteQuery(() => transformed())
        : remoteQueryError(new Error("offline"))
    );
    const { rerender } = await render(Harness, { props: { result: window(0) } });
    await expect
      .element(page.getByRole("button", { name: "Pause", exact: true }))
      .toBeInTheDocument();

    await rerender({ result: window(12) });

    await expect
      .element(page.getByRole("alert"))
      .toMatchTextContent("The chart data could not be loaded.");
    await expect
      .element(page.getByRole("button", { name: "Play", exact: true }))
      .toBeInTheDocument();
    await expect
      .element(page.getByRole("button", { name: "Pause", exact: true }))
      .not.toBeInTheDocument();
  });
});

describe("ReplayView ends", () => {
  const event = (kind: AlertReplayEventKind, hour: number, endedHour?: number) => ({
    at: new Date(start + hour * HOUR).toISOString(),
    endedAt: endedHour === undefined ? undefined : new Date(start + endedHour * HOUR).toISOString(),
    ruleId: "R1",
    ruleName: "Night low",
    severity: AlertRuleSeverity.Warning,
    kind,
  });
  const bars = (testId: string) =>
    Array.from(document.querySelectorAll(`[data-testid="${testId}"]`)).map((bar) =>
      bar.getAttribute("data-open")
    );

  it("lists the end of an alert, and draws the alert up to it", async () => {
    getChartData.mockReturnValue(remoteQuery(() => transformed()));

    await render(Harness, {
      props: {
        result: {
          ...window(0),
          events: [event(AlertReplayEventKind.Fired, 0, 0), event(AlertReplayEventKind.Closed, 0)],
        },
      },
    });

    const list = page.getByTestId("replay-events");
    await expect.element(list.getByText("Ended", { exact: true })).toBeVisible();
    await expect.poll(() => bars("alert-span")).toEqual(["false"]);
    expect(bars("event-span")).toEqual(["false"]);
  });

  it("draws an alert with no end as still active at the end of the window", async () => {
    getChartData.mockReturnValue(remoteQuery(() => transformed()));

    await render(Harness, {
      props: { result: { ...window(0), events: [event(AlertReplayEventKind.Fired, 0)] } },
    });

    await expect.poll(() => bars("alert-span")).toEqual(["true"]);
    expect(bars("event-span")).toEqual(["true"]);
  });
});
