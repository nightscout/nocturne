import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { describe, it, expect, beforeEach, vi } from "vitest";
import { error } from "@sveltejs/kit";
import { page as pageState } from "$app/state";
import {
  ChannelType,
  type AlertRuleResponse,
  type ChannelStatusEntry,
  type TenantAlertSettingsResponse,
} from "@nocturne/api-client";
import { ALERT_SETTING_OPTIONS } from "#lib/test-stubs/alert-setting-options.js";
import { remoteCommand, remoteQuery } from "#lib/test-stubs/remote-resource.js";

const { toastError } = vi.hoisted(() => ({ toastError: vi.fn() }));

const lowRule = {
  id: "11111111-1111-1111-1111-111111111111",
  name: "Nighttime low",
  isEnabled: true,
  severity: "warning",
  conditionType: "glucose_below",
  conditionParams: {},
  channels: [],
  coversLow: true,
  isLastLowCover: false,
} as unknown as AlertRuleResponse;

let rules: AlertRuleResponse[] = [lowRule];

// The backing values are module-level so each read hands back the same object:
// a resource that answered a fresh array every access would restart any effect
// deriving from it.
let activeAlerts: unknown[] = [];
let alertHistory = { items: [] as unknown[], totalCount: 0, startedCount: 0 };
let historyAsked: unknown[] = [];

// `setRuleEnabled` is the shortest write path on the page (one click, no dialog), so
// it stands in for the server's refusal.
let setEnabledImpl: (arg: unknown) => Promise<unknown>;
let deleteImpl: () => Promise<unknown>;
let testFireImpl: (id: unknown) => Promise<unknown>;

vi.mock("#lib/api/generated/alertRules.generated.remote.js", () => ({
  getRules: () => remoteQuery(() => rules),
  getSettingOptions: () => remoteQuery(() => ALERT_SETTING_OPTIONS),
  deleteRule: remoteCommand(() => deleteImpl()),
  setRuleEnabled: remoteCommand((arg) => setEnabledImpl(arg)),
  testFire: remoteCommand((id) => testFireImpl(id)),
  getInAppRecipients: () => remoteQuery(() => []),
}));

vi.mock("#lib/api/generated/alerts.generated.remote.js", () => ({
  getActiveAlerts: () => remoteQuery(() => activeAlerts),
  getAlertHistory: (request: unknown) => {
    historyAsked.push(request);
    return remoteQuery(() => alertHistory);
  },
  acknowledge: remoteCommand(() => undefined),
}));

let dndSettings: TenantAlertSettingsResponse | null = null;
let channelStatuses: ChannelStatusEntry[] = [];
let dndUpdates: unknown[] = [];

vi.mock("#lib/api/generated/tenantAlertSettings.generated.remote.js", () => ({
  get: () => remoteQuery(() => dndSettings),
  update: remoteCommand((request) => {
    dndUpdates.push(request);
  }),
  getRelayFallback: () => remoteQuery(() => ({ channels: [], allowedChannelTypes: [] })),
  updateRelayFallback: remoteCommand(() => undefined),
}));

vi.mock("#lib/api/generated/systems.generated.remote.js", () => ({
  getChannelStatuses: () => remoteQuery(() => ({ channels: channelStatuses })),
}));
vi.mock("svelte-sonner", () => ({ toast: { error: toastError } }));

import AlertsPage from "./+page.svelte";
import { words } from "#lib/test-utils/words.js";

const ruleName = () => page.getByText("Nighttime low");
const newRuleButton = () => page.getByRole("button", { name: "New alert" });
const enableSwitch = () => page.getByRole("switch", { name: "Enable rule" });
const rowActions = () => page.getByRole("button", { name: "Row actions" });

const turnOff = { id: lowRule.id, request: { enabled: false } };

describe("alerts page", () => {
  beforeEach(() => {
    setEnabledImpl = () => Promise.resolve();
    deleteImpl = () => Promise.resolve();
    testFireImpl = () => Promise.resolve({ notSent: [] });
    rules = [lowRule];
    dndSettings = null;
    channelStatuses = [];
    dndUpdates = [];
    activeAlerts = [];
    alertHistory = { items: [], totalCount: 0, startedCount: 0 };
    historyAsked = [];
    toastError.mockClear();
    pageState.data = {};
  });

  it.each([
    ["a rule sends to a chat", ChannelType.TelegramGroup, true],
    ["no rule sends to a chat", ChannelType.Webhook, false],
  ])("offers the fallback channels only when %s", async (_when, channelType, offered) => {
    rules = [{ ...lowRule, channels: [{ channelType, destination: "x" }] }];
    channelStatuses = [
      { channelType: ChannelType.TelegramGroup, fallsBack: true, viaRelay: false },
      { channelType: ChannelType.Webhook, fallsBack: false, viaRelay: false },
    ];

    await render(AlertsPage, {});

    await expect.element(ruleName()).toBeVisible();
    expect(page.getByTestId("relay-fallback-card").elements()).toHaveLength(offered ? 1 : 0);
  });

  it("shows the server's count of the last 7 days, however few rows came with it", async () => {
    alertHistory = {
      items: [{ id: "h1", startedAt: new Date().toISOString() }],
      totalCount: 136,
      startedCount: 137,
    };
    const before = Date.now();

    await render(AlertsPage, {});

    await expect.element(page.getByText("137", { exact: true })).toBeVisible();
    expect(page.getByText("137+").elements()).toHaveLength(0);
    const { from } = historyAsked[0] as { from: string };
    const days = (before - new Date(from).getTime()) / 86_400_000;
    expect(days).toBeGreaterThanOrEqual(7);
    expect(days).toBeLessThan(7.01);
  });

  it("says what met an active alert", async () => {
    activeAlerts = [
      {
        id: "a1",
        ruleName: "Low soon",
        severity: "warning",
        startedAt: new Date().toISOString(),
        metBy: [{ leafId: 0, kind: "predicted", curve: "cob", offsetMinutes: 25, value: 62 }],
      },
    ];

    await render(AlertsPage, {});

    await expect.element(page.getByText("COB forecast: 62 mg/dL in 25 minutes")).toBeVisible();
  });

  it.each([
    ["without", []],
    ["with", ["alerts.readwrite"]],
  ])(
    "links to the sounds page for a reader %s alerts.readwrite",
    async (_, effectivePermissions) => {
      pageState.data = { effectivePermissions };

      await render(AlertsPage, {});

      await expect.element(ruleName()).toBeVisible();
      await expect
        .element(page.getByRole("link", { name: "Sounds" }))
        .toHaveAttribute("href", "/alerts/sounds");
    }
  );

  it.each([
    ["without", []],
    ["with", ["alerts.readwrite"]],
  ])(
    "links to the in-app alarm page for a reader %s alerts.readwrite",
    async (_, effectivePermissions) => {
      pageState.data = { effectivePermissions };

      await render(AlertsPage, {});

      await expect.element(ruleName()).toBeVisible();
      await expect
        .element(page.getByRole("link", { name: "In-app alarm" }))
        .toHaveAttribute("href", "/alerts/in-app-alarm");
    }
  );

  it("shows the Do not disturb notice for a schedule in effect, without a way to turn it off", async () => {
    pageState.data = { effectivePermissions: ["alerts.readwrite"] };
    dndSettings = {
      dndManualActive: false,
      dndScheduleEnabled: true,
      dndScheduleActiveNow: true,
    };

    await render(AlertsPage, {});

    await expect.element(page.getByText(/Do not disturb is on/)).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Disable" })).not.toBeInTheDocument();
  });

  it("offers to turn off a manual mute from the Do not disturb notice", async () => {
    pageState.data = { effectivePermissions: ["alerts.readwrite"] };
    dndSettings = { dndManualActive: true, dndScheduleEnabled: false };

    await render(AlertsPage, {});

    await expect.element(page.getByText(/Do not disturb is on/)).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Disable" })).toBeVisible();
  });

  it("turns off a manual mute and keeps the quiet hours", async () => {
    pageState.data = { effectivePermissions: ["alerts.readwrite"] };
    dndSettings = {
      dndManualActive: true,
      dndManualUntil: "2099-01-01T00:00:00Z",
      dndScheduleEnabled: true,
      dndScheduleStart: "22:00",
      dndScheduleEnd: "06:00",
    };

    await render(AlertsPage, {});
    await page.getByRole("button", { name: "Disable" }).click();

    await expect.poll(() => dndUpdates).toHaveLength(1);
    expect(dndUpdates[0]).toEqual({
      dndManualActive: false,
      dndManualUntil: undefined,
      dndScheduleEnabled: true,
      dndScheduleStart: "22:00",
      dndScheduleEnd: "06:00",
    });
  });

  it("shows no Do not disturb notice for a schedule that is not in effect", async () => {
    pageState.data = { effectivePermissions: ["alerts.readwrite"] };
    dndSettings = { dndManualActive: false, dndScheduleEnabled: true, dndScheduleActiveNow: false };

    await render(AlertsPage, {});

    await expect.element(ruleName()).toBeVisible();
    await expect.element(page.getByText(/Do not disturb is on/)).not.toBeInTheDocument();
  });

  it("hides the write controls from a member without alerts.readwrite", async () => {
    pageState.data = { effectivePermissions: ["alerts.read"] };

    await render(AlertsPage, {});

    // Anchor on the loaded list first: the boundary's pending snippet would
    // otherwise satisfy every absence assertion below.
    await expect.element(ruleName()).toBeVisible();
    await expect.element(newRuleButton()).not.toBeInTheDocument();
    await expect.element(enableSwitch()).not.toBeInTheDocument();
    await expect.element(rowActions()).not.toBeInTheDocument();
  });

  it.each([
    [["alerts.read"], false],
    [["alerts.readwrite"], true],
  ])("says what to do about a rule that needs review to %s: %s", async (granted, told) => {
    pageState.data = { effectivePermissions: granted };
    rules = [{ ...lowRule, reviewReasons: ["severity_unrecognized"] }];

    await render(AlertsPage, {});

    await expect.element(page.getByText(/so the rule shows it as critical\./)).toBeVisible();
    expect(page.getByText(/Check its severity and save it\./).elements()).toHaveLength(
      told ? 1 : 0
    );
  });

  it.each([
    [["alerts.read"], /There are no alert rules/],
    [["alerts.readwrite"], /Add an alert so Nocturne can notify you/],
  ])("words the empty list for a reader with %s", async (granted, body) => {
    pageState.data = { effectivePermissions: granted };
    rules = [];

    await render(AlertsPage, {});

    await expect.element(page.getByText(body)).toBeVisible();
    expect(page.getByText(/Add an alert/).elements()).toHaveLength(
      granted.includes("alerts.readwrite") ? 1 : 0
    );
  });

  it("shows the write controls to a member holding alerts.readwrite", async () => {
    pageState.data = { effectivePermissions: ["alerts.readwrite"] };

    await render(AlertsPage, {});

    await expect.element(ruleName()).toBeVisible();
    await expect.element(newRuleButton()).toBeVisible();
    await expect.element(enableSwitch()).toBeVisible();
  });

  it.each([
    ["on", true],
    ["off", false],
  ])("asks for the rule to be %s when the switch showed the other state", async (_, enabled) => {
    pageState.data = { effectivePermissions: ["alerts.readwrite"] };
    rules = [{ ...lowRule, isEnabled: !enabled }];
    const setEnabled = vi.fn((_: unknown) => Promise.resolve());
    setEnabledImpl = setEnabled;

    render(AlertsPage, {});

    await expect.element(enableSwitch()).toHaveAttribute("aria-checked", String(!enabled));
    await enableSwitch().click();

    await vi.waitFor(() =>
      expect(setEnabled).toHaveBeenCalledExactlyOnceWith({
        id: lowRule.id,
        request: { enabled },
      })
    );
  });

  it("turns on a rule that would be the last low cover without asking", async () => {
    pageState.data = { effectivePermissions: ["alerts.readwrite"] };
    rules = [{ ...lowRule, isEnabled: false, isLastLowCover: true }];
    const setEnabled = vi.fn((_: unknown) => Promise.resolve());
    setEnabledImpl = setEnabled;

    render(AlertsPage, {});

    await expect.element(enableSwitch()).toBeVisible();
    await enableSwitch().click();

    await vi.waitFor(() => expect(setEnabled).toHaveBeenCalledOnce());
    await expect
      .element(page.getByText(/No alert for low glucose will remain/))
      .not.toBeInTheDocument();
  });

  it("surfaces a refused change of state instead of discarding it", async () => {
    pageState.data = { effectivePermissions: ["alerts.readwrite"] };
    setEnabledImpl = async () => error(403, "Forbidden");

    await render(AlertsPage, {});

    await expect.element(enableSwitch()).toBeVisible();
    await enableSwitch().click();

    await vi.waitFor(() =>
      expect(toastError).toHaveBeenCalledWith(
        "Changing alerts requires the alerts.readwrite permission."
      )
    );
  });

  it("says which condition keeps a rule from being turned on", async () => {
    pageState.data = { effectivePermissions: ["alerts.readwrite"] };
    setEnabledImpl = async () =>
      error(400, {
        message: "The rule's conditions cannot be saved.",
        issues: [{ scope: "condition", path: "root", reason: "not_found", field: "alert_id" }],
      } as App.Error);

    await render(AlertsPage, {});

    await expect.element(enableSwitch()).toBeVisible();
    await enableSwitch().click();

    await vi.waitFor(() =>
      expect(toastError).toHaveBeenCalledWith(
        "An alert-state condition uses a rule that does not exist, so this rule cannot alert. Choose another rule, or remove the condition."
      )
    );
  });

  it("surfaces a stale rule as gone rather than as a permission problem", async () => {
    pageState.data = { effectivePermissions: ["alerts.readwrite"] };
    setEnabledImpl = async () => error(404, "Not Found");

    await render(AlertsPage, {});

    await expect.element(enableSwitch()).toBeVisible();
    await enableSwitch().click();

    await vi.waitFor(() =>
      expect(toastError).toHaveBeenCalledWith(
        "That item no longer exists. Refresh the page to see what is there now."
      )
    );
  });

  describe("low glucose coverage", () => {
    const noLowAlert = () => page.getByText(/No alert is on for low glucose/);
    const addLowAlert = () => page.getByRole("button", { name: "Add a low alert" });
    const lastCoverDialog = () => page.getByText(/No alert for low glucose will remain/);

    it("warns when no rule covers low glucose, with a way to add one", async () => {
      pageState.data = { effectivePermissions: ["alerts.readwrite"] };
      rules = [{ ...lowRule, coversLow: false }];

      await render(AlertsPage, {});

      await expect.element(ruleName()).toBeVisible();
      await expect.element(noLowAlert()).toBeVisible();
      await expect.element(addLowAlert()).toBeVisible();
    });

    it("shows no warning while a rule covers low glucose", async () => {
      pageState.data = { effectivePermissions: ["alerts.readwrite"] };

      await render(AlertsPage, {});

      await expect.element(ruleName()).toBeVisible();
      await expect.element(noLowAlert()).not.toBeInTheDocument();
    });

    it("leaves the empty state to say a tenant with no rules has no alert", async () => {
      pageState.data = { effectivePermissions: ["alerts.readwrite"] };
      rules = [];

      await render(AlertsPage, {});

      await expect.element(page.getByText("No alerts yet")).toBeVisible();
      await expect.element(noLowAlert()).not.toBeInTheDocument();
    });

    it("offers no add action to a member who cannot change alerts", async () => {
      pageState.data = { effectivePermissions: ["alerts.read"] };
      rules = [{ ...lowRule, coversLow: false }];

      await render(AlertsPage, {});

      await expect.element(noLowAlert()).toBeVisible();
      await expect.element(addLowAlert()).not.toBeInTheDocument();
    });

    it("asks before turning off the last rule that covers low glucose", async () => {
      pageState.data = { effectivePermissions: ["alerts.readwrite"] };
      rules = [{ ...lowRule, isLastLowCover: true }];
      const setEnabled = vi.fn((_: unknown) => Promise.resolve());
      setEnabledImpl = setEnabled;

      await render(AlertsPage, {});

      await expect.element(enableSwitch()).toBeVisible();
      await enableSwitch().click();

      await expect.element(lastCoverDialog()).toBeVisible();
      expect(setEnabled).not.toHaveBeenCalled();

      await page.getByRole("button", { name: "Disable", exact: true }).click();
      await vi.waitFor(() => expect(setEnabled).toHaveBeenCalledExactlyOnceWith(turnOff));
    });

    it("turns off a rule that is not the last cover without asking", async () => {
      pageState.data = { effectivePermissions: ["alerts.readwrite"] };
      const setEnabled = vi.fn((_: unknown) => Promise.resolve());
      setEnabledImpl = setEnabled;

      await render(AlertsPage, {});

      await expect.element(enableSwitch()).toBeVisible();
      await enableSwitch().click();

      await vi.waitFor(() => expect(setEnabled).toHaveBeenCalledExactlyOnceWith(turnOff));
      await expect.element(lastCoverDialog()).not.toBeInTheDocument();
    });

    it("asks before deleting the last rule that covers low glucose", async () => {
      pageState.data = { effectivePermissions: ["alerts.readwrite"] };
      rules = [{ ...lowRule, isLastLowCover: true }];
      const deleted = vi.fn(() => Promise.resolve());
      deleteImpl = deleted;

      await render(AlertsPage, {});

      await expect.element(ruleName()).toBeVisible();
      await rowActions().click();
      await page.getByRole("menuitem", { name: /Delete/i }).click();

      await expect.element(lastCoverDialog()).toBeVisible();
      expect(deleted).not.toHaveBeenCalled();
    });

    it("words the delete confirmation without the low warning for any other rule", async () => {
      pageState.data = { effectivePermissions: ["alerts.readwrite"] };

      await render(AlertsPage, {});

      await expect.element(ruleName()).toBeVisible();
      await rowActions().click();
      await page.getByRole("menuitem", { name: /Delete/i }).click();

      await expect.element(page.getByText(words("This action cannot be undone"))).toBeVisible();
      await expect.element(lastCoverDialog()).not.toBeInTheDocument();
    });
  });

  describe("test fire", () => {
    const sendTest = async () => {
      await expect.element(ruleName()).toBeVisible();
      await rowActions().click();
      await page.getByRole("menuitem", { name: /Test fire/i }).click();
      await userEvent.keyboard("{Escape}");
    };

    it("lists each channel that did not get the test alert, with the reason", async () => {
      pageState.data = { effectivePermissions: ["alerts.readwrite"] };
      rules = [
        {
          ...lowRule,
          channels: [
            { id: "c0", channelType: "webhook", destinationLabel: "Site A", sortOrder: 0 },
            { id: "c1", channelType: "webhook", destinationLabel: "Site B", sortOrder: 1 },
          ],
        } as unknown as AlertRuleResponse,
      ];
      testFireImpl = () =>
        Promise.resolve({ notSent: [{ index: 1, channelType: "webhook", state: "stopped" }] });

      await render(AlertsPage, {});
      await sendTest();

      await expect
        .element(page.getByText("The test alert for Nighttime low did not go to every channel."))
        .toBeVisible();
      await expect
        .element(page.getByText("Site B did not get the test alert. This channel has stopped."))
        .toBeVisible();
      expect(page.getByText(/Site A did not get the test alert/).elements()).toHaveLength(0);
    });

    it("says nothing of channels when the test alert went to every one", async () => {
      pageState.data = { effectivePermissions: ["alerts.readwrite"] };
      const fired = vi.fn(() => Promise.resolve({ notSent: [] }));
      testFireImpl = fired;

      await render(AlertsPage, {});
      await sendTest();

      await vi.waitFor(() => expect(fired).toHaveBeenCalledOnce());
      expect(page.getByText(/did not go to every channel/).elements()).toHaveLength(0);
      expect(toastError).not.toHaveBeenCalled();
    });

    const twoRules = () =>
      [
        {
          ...lowRule,
          id: "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa",
          name: "Rule A",
          channels: [
            { id: "a0", channelType: "webhook", destinationLabel: "Site A", sortOrder: 0 },
          ],
        },
        {
          ...lowRule,
          id: "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb",
          name: "Rule B",
          channels: [
            { id: "b0", channelType: "webhook", destinationLabel: "Site B", sortOrder: 0 },
          ],
        },
      ] as unknown as AlertRuleResponse[];

    it("shows the answer of the latest test alert when an earlier one answers last", async () => {
      pageState.data = { effectivePermissions: ["alerts.readwrite"] };
      rules = twoRules();
      const answers = new Map<string, (value: unknown) => void>();
      testFireImpl = (id) => new Promise((resolve) => answers.set(id as string, resolve));
      const stopped = { notSent: [{ index: 0, channelType: "webhook", state: "stopped" }] };

      await render(AlertsPage, {});
      await expect.element(page.getByText("Rule A")).toBeVisible();
      for (const row of [0, 1]) {
        await rowActions().nth(row).click();
        await page.getByRole("menuitem", { name: /Test fire/i }).click();
        await userEvent.keyboard("{Escape}");
      }
      await vi.waitFor(() => expect(answers.size).toBe(2));

      answers.get("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb")!(stopped);
      await expect
        .element(page.getByText("The test alert for Rule B did not go to every channel."))
        .toBeVisible();

      answers.get("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa")!(stopped);
      await new Promise((resolve) => setTimeout(resolve, 100));

      await expect
        .element(page.getByText("The test alert for Rule B did not go to every channel."))
        .toBeVisible();
      expect(page.getByText(/Rule A did not go to every channel/).elements()).toHaveLength(0);
      expect(page.getByText(/Site A did not get the test alert/).elements()).toHaveLength(0);
    });

    it("keeps a row marked as testing until its own test alert answers", async () => {
      pageState.data = { effectivePermissions: ["alerts.readwrite"] };
      rules = twoRules();
      const answers = new Map<string, (value: unknown) => void>();
      testFireImpl = (id) => new Promise((resolve) => answers.set(id as string, resolve));

      await render(AlertsPage, {});
      await expect.element(page.getByText("Rule A")).toBeVisible();
      for (const row of [0, 1]) {
        await rowActions().nth(row).click();
        await page.getByRole("menuitem", { name: /Test fire/i }).click();
        await userEvent.keyboard("{Escape}");
      }
      await vi.waitFor(() => expect(answers.size).toBe(2));

      answers.get("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb")!({ notSent: [] });
      await new Promise((resolve) => setTimeout(resolve, 100));

      await rowActions().first().click();
      await expect.element(page.getByRole("menuitem", { name: /Test fire/i })).toBeDisabled();
    });

    it("drops the list of a rule that is deleted", async () => {
      pageState.data = { effectivePermissions: ["alerts.readwrite"] };
      testFireImpl = () =>
        Promise.resolve({ notSent: [{ index: 0, channelType: "webhook", state: "stopped" }] });

      await render(AlertsPage, {});
      await sendTest();
      await expect
        .element(page.getByText("The test alert for Nighttime low did not go to every channel."))
        .toBeVisible();

      await rowActions().click();
      await page.getByRole("menuitem", { name: /Delete/i }).click();
      await page.getByRole("button", { name: "Delete", exact: true }).click();

      await expect
        .element(page.getByText("The test alert for Nighttime low did not go to every channel."))
        .not.toBeInTheDocument();
    });
  });
});
