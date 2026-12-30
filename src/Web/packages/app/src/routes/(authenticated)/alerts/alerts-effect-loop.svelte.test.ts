import { render } from "vitest-browser-svelte";
import { cdp, page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { page as pageState } from "$app/state";
import { ALERT_PRESETS } from "#lib/test-stubs/alert-presets.js";
import { ALERT_SETTING_OPTIONS } from "#lib/test-stubs/alert-setting-options.js";
import { answerRemotes, answers, sent } from "#lib/test-stubs/kit-remote.js";
import { refreshEveryQuery } from "#lib/test-stubs/kit-client.js";

vi.mock(
  "../../../../node_modules/@sveltejs/kit/src/runtime/client/client.js",
  async () => (await import("#lib/test-stubs/kit-client.js")).router
);
vi.mock(
  "../../../../node_modules/@sveltejs/kit/src/runtime/app/state/client.svelte.js",
  async () => (await import("#lib/test-stubs/kit-client.js")).state
);
vi.mock(
  "../../../../node_modules/@sveltejs/kit/src/runtime/app/paths/client.js",
  async () => (await import("#lib/test-stubs/kit-client.js")).paths
);
vi.mock("$app/state", () => import("#lib/test-stubs/alert-editor-route.svelte.js"));

vi.mock("#lib/api/generated/alertRules.generated.remote.js", async () =>
  (await import("#lib/test-stubs/kit-remote.js")).remoteModule({
    queries: ["getRules", "getRule", "getSettingOptions", "getPresets", "getInAppRecipients"],
    commands: [
      "createRule",
      "updateRule",
      "deleteRule",
      "setRuleEnabled",
      "testFire",
      "testFireDryRun",
      "keepChannel",
      "suggestAutoResolve",
      "checkAutoResolveOverlap",
      "classifyForecastUse",
      "classifyRelayChannelRequirement",
    ],
  })
);
vi.mock("#lib/api/generated/alerts.generated.remote.js", async () =>
  (await import("#lib/test-stubs/kit-remote.js")).remoteModule({
    queries: ["getActiveAlerts", "getAlertHistory", "getHoldBacks"],
    commands: ["acknowledge", "acknowledgeExcursion", "markSeen", "snoozeInstance"],
  })
);
vi.mock("#lib/api/generated/alertReplays.generated.remote.js", async () =>
  (await import("#lib/test-stubs/kit-remote.js")).remoteModule({
    commands: ["replay", "replayDryRun", "findFirings"],
  })
);
vi.mock("#lib/api/generated/stateSpans.generated.remote.js", async () =>
  (await import("#lib/test-stubs/kit-remote.js")).remoteModule({
    queries: ["getOpenStateSpans"],
    commands: ["updateStateSpan"],
  })
);
vi.mock("#lib/api/generated/linkedPlatforms.generated.remote.js", async () =>
  (await import("#lib/test-stubs/kit-remote.js")).remoteModule({ queries: ["getLinkedPlatforms"] })
);
vi.mock("#lib/api/generated/systems.generated.remote.js", async () =>
  (await import("#lib/test-stubs/kit-remote.js")).remoteModule({ queries: ["getChannelStatuses"] })
);
vi.mock("#lib/api/generated/clientDevices.generated.remote.js", async () =>
  (await import("#lib/test-stubs/kit-remote.js")).remoteModule({
    queries: ["getCapabilityCatalog"],
  })
);
vi.mock("#lib/api/generated/trackers.generated.remote.js", async () =>
  (await import("#lib/test-stubs/kit-remote.js")).remoteModule({ queries: ["getDefinitions"] })
);
vi.mock("#lib/api/generated/tenantAlertSettings.generated.remote.js", async () =>
  (await import("#lib/test-stubs/kit-remote.js")).remoteModule({
    queries: ["get", "getRelayFallback"],
    commands: ["update", "updateRelayFallback"],
  })
);
vi.mock("#lib/api/generated/uiSettings.generated.remote.js", async () =>
  (await import("#lib/test-stubs/kit-remote.js")).remoteModule({ queries: ["getEffectiveAlarm"] })
);
vi.mock("#lib/api/predictions.remote.js", async () =>
  (await import("#lib/test-stubs/kit-remote.js")).remoteModule({ queries: ["getPredictionStatus"] })
);

import AlertSurfaces from "#lib/components/alerts/AlertSurfaces.svelte";
import AlertsPage from "./+page.svelte";
import RuleEditorPage from "./[id]/+page.svelte";
import DndPage from "./dnd/+page.svelte";
import HistoryPage from "./history/+page.svelte";
import NewAlertPage from "./new/+page.svelte";
import SimulatorPage from "./simulator/+page.svelte";

const LOW = "11111111-1111-1111-1111-111111111111";
const threshold = (operator: string, value: number) => ({
  type: "threshold",
  threshold: { operator, value },
});
const low = {
  id: LOW,
  name: "Nighttime low",
  isEnabled: true,
  severity: "warning",
  conditionType: "threshold",
  conditionParams: { operator: "<", value: 70 },
  channels: [{ id: "c1", channelType: "webhook", destination: "https://example.test" }],
  coversLow: true,
};
const high = { ...low, id: "22222222-2222-2222-2222-222222222222", name: "High", coversLow: false };
const forecast = {
  ...low,
  conditionType: "predicted",
  conditionParams: { operator: "<", value: 70, within_minutes: 20 },
};
const relayed = { ...low, channels: [{ id: "c1", channelType: "discord_channel" }] };
const alert = (id: string, over: object = {}) => ({
  id,
  alertRuleId: LOW,
  ruleName: `Alert ${id}`,
  severity: "warning",
  startedAt: "2026-12-29T01:00:00Z",
  ...over,
});

/** Longer than the 400 ms an effect waits for the person to stop editing. */
const settle = (ms = 700) => new Promise((resolve) => setTimeout(resolve, ms));
const count = (name: string) => sent.filter((s) => s === name).length;

/** Expects the page to ask `command` once, with time for a loop to show. */
async function expectAskedOnce(command: string) {
  await expect.poll(() => count(command), { timeout: 10_000 }).toBeGreaterThan(0);
  await settle();
  expect({ errors: [...new Set(run.errors)], asked: count(command) }).toEqual({
    errors: [],
    asked: 1,
  });
}

let run: ReturnType<typeof answerRemotes>;

beforeEach(async () => {
  await page.viewport(1280, 900);
  Object.assign(answers, {
    getRules: [low, high],
    getRule: low,
    getSettingOptions: ALERT_SETTING_OPTIONS,
    getPresets: ALERT_PRESETS,
    getInAppRecipients: [],
    getActiveAlerts: [],
    getHoldBacks: [],
    getEffectiveAlarm: null,
    replay: { events: [] },
    getAlertHistory: { items: [], totalCount: 0, startedCount: 0 },
    get: { dndManualActive: false, dndScheduleEnabled: false },
    getRelayFallback: { channels: [], allowedChannelTypes: [] },
    getOpenStateSpans: [],
    getLinkedPlatforms: { platforms: [] },
    getChannelStatuses: {
      channels: [
        { channelType: "webhook", offered: true, requiresDestination: true },
        { channelType: "discord_channel", offered: true, viaRelay: false },
      ],
    },
    getCapabilityCatalog: { capabilities: [] },
    getDefinitions: [],
    getPredictionStatus: { available: true },
    checkAutoResolveOverlap: { overlaps: false },
    classifyForecastUse: { forecastUse: "none" },
    classifyRelayChannelRequirement: { requirement: "none" },
    findFirings: { firings: [], total: 0 },
  });
  (pageState.params as Record<string, string>).id = LOW;
  pageState.data = {
    effectivePermissions: ["alerts.readwrite", "alerts.acknowledge"],
    hasAccount: true,
  };
  run = answerRemotes();
});
afterEach(() => run.stop());

async function open(component: unknown) {
  try {
    await render(component as typeof AlertsPage);
  } catch (error) {
    run.errors.push(String(error));
  }
  await settle();
}

describe("the alerts list", () => {
  it.each([
    ["no rules", { getRules: [] }],
    ["several rules", {}],
    [
      "active, snoozed and critical alerts",
      {
        getActiveAlerts: [
          alert("a"),
          alert("b", { snoozedUntil: "2099-01-01T00:00:00Z" }),
          alert("c", { severity: "critical" }),
        ],
      },
    ],
  ])("settles with %s, also when live answers arrive", async (_with, change) => {
    Object.assign(answers, change);
    await render(AlertSurfaces);
    await open(AlertsPage);
    await expect.element(page.getByText("Alert rules", { exact: true })).toBeInTheDocument();
    answers.getActiveAlerts = [alert("d", { severity: "critical" }), alert("e")];
    refreshEveryQuery();
    await settle(100);
    answers.getActiveAlerts = [];
    refreshEveryQuery();
    await settle(100);

    expect(run.errors).toEqual([]);
    expect(count("getActiveAlerts")).toBeGreaterThan(2);
  });
});

describe("the other alerts pages", () => {
  it.each([
    ["Do not disturb", DndPage],
    ["Alert history", HistoryPage],
    ["Simulator", SimulatorPage],
  ])("settles on %s, also when read again", async (heading, component) => {
    await open(component);
    await expect.element(page.getByRole("heading", { name: heading }).first()).toBeVisible();
    refreshEveryQuery();
    await settle(100);

    expect(run.errors).toEqual([]);
  });

  const relay = (viaRelay: boolean) => ({
    channels: [{ channelType: "in_app", offered: true, viaRelay }],
  });
  it.each([
    ["no channel", false],
    ["a channel", true],
  ])(
    "settles on the new alert's delivery step while %s goes through the relay",
    async (_which, viaRelay) => {
      answers.getChannelStatuses = relay(viaRelay);
      await open(NewAlertPage);
      await page.getByTestId("alert-type-low").click();
      await page.getByRole("button", { name: "Next" }).click();
      await expect.element(page.getByRole("heading", { name: "Where it goes" })).toBeVisible();

      if (viaRelay) return expectAskedOnce("classifyRelayChannelRequirement");
      await settle();
      expect(run.errors).toEqual([]);
      expect(count("classifyRelayChannelRequirement")).toBe(0);
    }
  );
});

describe("the rule editor", () => {
  it("settles on a rule with none of the asked parts", async () => {
    await open(RuleEditorPage);

    await expect.element(page.getByRole("heading", { name: "Nighttime low" })).toBeVisible();
    await page.getByLabelText("Name").first().fill("Night low");
    refreshEveryQuery();
    await settle();
    expect(run.errors).toEqual([]);
  });

  it("settles on a rule that closes on a condition of its own", async () => {
    answers.getRule = {
      ...low,
      autoResolveEnabled: true,
      autoResolveParams: threshold(">", 80),
    };
    await open(RuleEditorPage);

    await expectAskedOnce("checkAutoResolveOverlap");
  });

  it("settles on a forecast rule while the forecast lacks a setting", async () => {
    answers.getRule = forecast;
    answers.getPredictionStatus = { available: false, missingSetting: "isf" };
    await open(RuleEditorPage);

    await expectAskedOnce("classifyForecastUse");
  });

  it.each([
    ["the rule", "getRule", forecast],
    [
      "the state of the forecast",
      "getPredictionStatus",
      { available: false, missingSetting: "isf" },
    ],
  ])(
    "says that the forecast is off when %s comes last, after a garbage collection",
    async (_which, last, value) => {
      let answer = (_: unknown) => {};
      Object.assign(answers, {
        getRule: forecast,
        getPredictionStatus: { available: false, missingSetting: "isf" },
        classifyForecastUse: { forecastUse: "required" },
        [last]: new Promise((resolve) => (answer = resolve)),
      });
      await open(RuleEditorPage);
      expect(count(last)).toBe(1);

      await cdp().send("HeapProfiler.collectGarbage");
      await settle(100);
      answer(value);

      await expectAskedOnce("classifyForecastUse");
      await expect.element(page.getByTestId("rule-forecast-off")).toBeVisible();
    }
  );

  it("settles on a rule while a channel goes through the relay", async () => {
    answers.getRule = relayed;
    answers.getChannelStatuses = {
      channels: [{ channelType: "discord_channel", offered: true, viaRelay: true }],
    };
    await open(RuleEditorPage);

    await expectAskedOnce("classifyRelayChannelRequirement");
  });
});
