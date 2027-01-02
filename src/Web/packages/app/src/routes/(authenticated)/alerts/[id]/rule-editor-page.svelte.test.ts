import { render } from "vitest-browser-svelte";
import { cdp, page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { SvelteMap } from "svelte/reactivity";
import { toast } from "svelte-sonner";
import { page as pageState } from "$app/state";
import { DndScope, type AlertRuleResponse } from "@nocturne/api-client";
import {
  ALERT_SETTING_OPTIONS,
  TIGHT_ALERT_SETTING_OPTIONS,
} from "#lib/test-stubs/alert-setting-options.js";
import {
  pendingQuery,
  remoteCommand,
  remoteQuery,
  remoteQueryError,
} from "#lib/test-stubs/remote-resource.js";

const RULE_ID = "11111111-1111-1111-1111-111111111111";
const OTHER_RULE_ID = "22222222-2222-2222-2222-222222222222";

// Module-level so every read hands back the same object; a fresh value per access
// would re-run the effects that derive from it.
const original = {
  id: RULE_ID,
  name: "Nighttime low",
  isEnabled: true,
  severity: "warning",
  conditionType: "threshold",
  conditionParams: { operator: "<", value: 70 },
  channels: [],
} as unknown as AlertRuleResponse;
let rule = $state.raw(original);
const originalOther = {
  ...original,
  id: OTHER_RULE_ID,
  name: "Other rule",
} as unknown as AlertRuleResponse;
let otherRule = originalOther;
const lastCover = {
  ...original,
  coversLow: true,
  isLastLowCover: true,
} as unknown as AlertRuleResponse;
/** Answers that replace the rules above and that a test can change while the page is open. */
const stored = new SvelteMap<string, AlertRuleResponse>();
let rules = [rule];
let settingOptions = ALERT_SETTING_OPTIONS;
const openStates = new (class {
  current = $state.raw<unknown[]>([]);
})();
let history = { items: [] as unknown[], totalCount: 0 };
let unreadHistory: unknown;

const refusal = vi.hoisted(() => ({
  error: new Error("network down") as unknown,
  /** When set, the test alert is sent instead of refused. */
  testSends: false,
  /** The channels the answer says the test alert did not go to. */
  notSent: [] as unknown[],
  search: null as unknown,
  /** What each history check asked. */
  searched: [] as unknown[],
  /** What each replay asked. */
  replayed: [] as unknown[],
  update: (_input: unknown): Promise<unknown> => Promise.reject(refusal.error),
  remove: (): Promise<unknown> => Promise.reject(refusal.error),
  keep: (_input: unknown): Promise<unknown> => Promise.reject(new Error("not under test")),
}));

const relay = vi.hoisted(() => ({ requirement: "none" }));

vi.mock("#lib/api/generated/alertRules.generated.remote.js", () => ({
  getRules: () => remoteQuery(() => rules),
  getRule: (id: string) =>
    remoteQuery(() => stored.get(id) ?? (id === OTHER_RULE_ID ? otherRule : rule)),
  getSettingOptions: () => remoteQuery(() => settingOptions),
  updateRule: remoteCommand((input) => refusal.update(input)),
  deleteRule: remoteCommand(() => refusal.remove()),
  testFire: remoteCommand(() =>
    refusal.testSends
      ? Promise.resolve({ notSent: refusal.notSent })
      : Promise.reject(refusal.error)
  ),
  getInAppRecipients: () => remoteQuery(() => []),
  keepChannel: remoteCommand((input) => refusal.keep(input)),
  suggestAutoResolve: remoteCommand(() => Promise.resolve({ condition: null })),
  checkAutoResolveOverlap: remoteCommand(() => Promise.resolve({ overlaps: false })),
  classifyForecastUse: remoteCommand(() => Promise.resolve({ forecastUse: "none" })),
  classifyRelayChannelRequirement: remoteCommand(() =>
    Promise.resolve({ requirement: relay.requirement })
  ),
}));

vi.mock("#lib/api/generated/stateSpans.generated.remote.js", () => ({
  getOpenStateSpans: () => remoteQuery(() => openStates.current),
  updateStateSpan: remoteCommand((input) => refusal.update(input)),
}));

vi.mock("#lib/api/generated/alerts.generated.remote.js", () => ({
  getAlertHistory: () => unreadHistory ?? remoteQuery(() => history),
}));

vi.mock("#lib/api/generated/alertReplays.generated.remote.js", () => ({
  replay: remoteCommand(() => Promise.reject(refusal.error)),
  replayDryRun: remoteCommand((request) => {
    refusal.replayed.push(request);
    return Promise.reject(refusal.error);
  }),
  findFirings: remoteCommand((request) => {
    refusal.searched.push(request);
    return refusal.search ? Promise.resolve(refusal.search) : Promise.reject(refusal.error);
  }),
}));

vi.mock("#lib/api/generated/linkedPlatforms.generated.remote.js", () => ({
  getLinkedPlatforms: () => remoteQuery(() => ({ platforms: [] })),
}));

vi.mock("#lib/api/generated/systems.generated.remote.js", () => ({
  getChannelStatuses: () =>
    remoteQuery(() => ({
      channels: [
        { channelType: "webhook", offered: true, requiresDestination: true },
        { channelType: "discord_channel", offered: true, viaRelay: true },
      ],
    })),
}));

vi.mock("#lib/api/generated/clientDevices.generated.remote.js", () => ({
  getCapabilityCatalog: () => remoteQuery(() => ({ capabilities: [] })),
}));

vi.mock("#lib/api/generated/trackers.generated.remote.js", () => ({
  getDefinitions: () => remoteQuery(() => []),
}));

vi.mock("$app/state", () => import("#lib/test-stubs/alert-editor-route.svelte.js"));

import { tryToLeave } from "#lib/test-stubs/app-navigation.js";
import RuleEditorPage from "./+page.svelte";

function openRule(id: string, effectivePermissions = ["alerts.readwrite"]) {
  (pageState.params as Record<string, string>).id = id;
  pageState.data = { effectivePermissions };
}

describe("alert rule editor", () => {
  beforeEach(async () => {
    await page.viewport(1280, 900);
    refusal.error = new Error("network down");
    relay.requirement = "none";
    refusal.testSends = false;
    refusal.notSent = [];
    refusal.search = null;
    refusal.searched.length = 0;
    refusal.replayed.length = 0;
    history = { items: [], totalCount: 0 };
    refusal.update = () => Promise.reject(refusal.error);
    refusal.remove = () => Promise.reject(refusal.error);
    rule = original;
    otherRule = originalOther;
    rules = [original];
    stored.clear();
    openStates.current = [];
    settingOptions = ALERT_SETTING_OPTIONS;
  });

  afterEach(() => {
    vi.restoreAllMocks();
  });

  it("asks before it loses a change", async () => {
    openRule(RULE_ID);
    await render(RuleEditorPage, {});
    await expect.element(page.getByRole("heading", { name: "Nighttime low" })).toBeVisible();
    expect(tryToLeave("/alerts")).toBe(false);

    await page.getByLabelText("Name", { exact: true }).fill("Another name");
    expect(tryToLeave("/alerts")).toBe(true);
    await expect.element(page.getByRole("alertdialog")).toBeVisible();
  });

  it("sends the version it holds, and offers the alert as it is now when that is an old one", async () => {
    stored.set(RULE_ID, { ...original, version: "v1" });
    const sent: unknown[] = [];
    refusal.update = (input) => {
      sent.push((input as { request: { version?: string } }).request.version);
      return sent.length === 1
        ? Promise.resolve({ version: "v2" })
        : Promise.reject({ status: 409, body: { message: "changed", code: "rule_changed" } });
    };
    openRule(RULE_ID);
    render(RuleEditorPage);
    const name = page.getByLabelText("Name", { exact: true });
    const save = page.getByRole("button", { name: "Save", exact: true }).first();

    await name.fill("First");
    await save.click();
    await expect.poll(() => sent).toEqual(["v1"]);
    await name.fill("Second");
    await save.click();
    await expect.poll(() => sent).toEqual(["v1", "v2"]);
    await expect.element(page.getByText(/This alert changed after you opened it/)).toBeVisible();

    stored.set(RULE_ID, { ...original, name: "Changed by someone else", version: "v3" });
    await page.getByRole("button", { name: "Load alert again" }).click();
    await expect.element(name).toHaveValue("Changed by someone else");
    await expect
      .element(page.getByText(/This alert changed after you opened it/))
      .not.toBeInTheDocument();
    await name.fill("Third");
    await save.click();
    await expect.poll(() => sent).toEqual(["v1", "v2", "v3"]);
  });

  it("asks the user to try again when deleting the rule fails", async () => {
    openRule(RULE_ID);

    await render(RuleEditorPage, {});

    await expect.element(page.getByRole("heading", { name: "Nighttime low" })).toBeVisible();
    await page.getByRole("button", { name: "Delete" }).click();
    await page.getByRole("button", { name: "Delete", exact: true }).nth(1).click();

    await expect
      .element(page.getByText("Failed to delete the alert rule. Try again."))
      .toBeVisible();
  });

  it("asks the user to try again when the test alert cannot be sent", async () => {
    openRule(RULE_ID);

    await render(RuleEditorPage, {});

    const fire = page.getByRole("button", { name: "Send a test alert" });
    await expect.element(fire).toBeEnabled();
    await fire.click();

    await expect.element(page.getByText("Failed to send a test alert. Try again.")).toBeVisible();
  });

  it("does not show one rule's error on another rule", async () => {
    openRule(RULE_ID);

    await render(RuleEditorPage, {});

    const fire = page.getByRole("button", { name: "Send a test alert" });
    await expect.element(fire).toBeEnabled();
    await fire.click();
    await expect.element(page.getByText("Failed to send a test alert. Try again.")).toBeVisible();

    openRule(OTHER_RULE_ID);

    await expect.element(page.getByLabelText("Name")).toHaveValue("Other rule");
    await expect
      .element(page.getByText("Failed to send a test alert. Try again."))
      .not.toBeInTheDocument();
  });

  it("says that the test alert was sent", async () => {
    refusal.testSends = true;
    openRule(RULE_ID);

    await render(RuleEditorPage, {});

    await page.getByRole("button", { name: "Send a test alert" }).click();

    await expect
      .element(page.getByText("Test alert sent. Make sure that it arrived."))
      .toBeVisible();
    expect(page.getByText("The test alert did not go to every channel.").elements()).toHaveLength(
      0
    );
  });

  it("lists each channel that did not get the test alert, with the reason", async () => {
    refusal.testSends = true;
    refusal.notSent = [{ index: 1, channelType: "webhook", state: "stopped" }];
    rule = {
      ...original,
      channels: [
        {
          id: "c0",
          channelType: "webhook",
          destination: "https://example.test/a",
          destinationLabel: "Site A",
          sortOrder: 0,
        },
        {
          id: "c1",
          channelType: "webhook",
          destination: "https://example.test/b",
          destinationLabel: "Site B",
          sortOrder: 1,
        },
      ],
    } as unknown as AlertRuleResponse;
    openRule(RULE_ID);

    await render(RuleEditorPage, {});

    await page.getByRole("button", { name: "Send a test alert" }).click();

    await expect
      .element(page.getByText("The test alert did not go to every channel."))
      .toBeVisible();
    await expect
      .element(page.getByText("Site B did not get the test alert. This channel has stopped."))
      .toBeVisible();
    expect(page.getByText(/Site A did not get the test alert/).elements()).toHaveLength(0);
    expect(page.getByText("Test alert sent. Make sure that it arrived.").elements()).toHaveLength(
      0
    );
  });

  it("says how many times the alert would have started in the recent past", async () => {
    refusal.search = {
      searchedFrom: "2026-04-14T12:00:00Z",
      searchedTo: "2026-04-28T12:00:00Z",
      hasReadings: true,
      total: 2,
      firings: [
        { at: "2026-04-28T03:20:00Z", kind: "fired" },
        { at: "2026-04-26T02:05:00Z", kind: "fired" },
      ],
    };
    openRule(RULE_ID);

    await render(RuleEditorPage, {});

    await expect
      .element(page.getByTestId("alert-history-count"))
      .toMatchTextContent("This alert would have started 2 times in the last 14 days.");
  });

  it("checks the history again when the closing condition changes", async () => {
    rule = {
      ...original,
      autoResolveEnabled: true,
      autoResolveParams: { type: "threshold", threshold: { operator: ">", value: 80 } },
    } as unknown as AlertRuleResponse;
    openRule(RULE_ID);

    await render(RuleEditorPage, {});
    await expect.poll(() => refusal.searched).toHaveLength(1);
    await page
      .getByTestId("alert-auto-resolve-card")
      .getByRole("spinbutton", { name: "Value" })
      .fill("90");

    await expect.poll(() => refusal.searched, { timeout: 5000 }).toHaveLength(2);
    expect(refusal.searched[1]).toMatchObject({
      rule: {
        autoResolveEnabled: true,
        autoResolveParams: JSON.stringify({
          schema_version: 2,
          type: "threshold",
          threshold: { operator: ">", value: 90 },
        }),
      },
    });
  });

  describe("an edit while a save runs", () => {
    const save = () => page.getByRole("button", { name: "Save" });
    const name = () => page.getByLabelText("Name", { exact: true });
    const threshold = (value: number) => ({
      type: "threshold",
      threshold: { operator: "<", value },
    });

    /** A save that waits for `answer`, with the bodies it was sent. */
    function slowSave() {
      let answer = () => {};
      const sent: { request: Record<string, unknown> }[] = [];
      refusal.update = (input) => {
        sent.push(input as (typeof sent)[number]);
        return new Promise((resolve) => (answer = () => resolve(undefined)));
      };
      return { sent, answer: () => answer() };
    }

    it("can still be saved, and is asked about on leaving", async () => {
      const saving = slowSave();
      openRule(RULE_ID);
      await render(RuleEditorPage, {});
      await name().fill("First");
      await save().click();
      await expect.poll(() => saving.sent.length).toBe(1);

      await name().fill("Second");
      saving.answer();

      await expect.element(save()).toBeEnabled();
      expect(saving.sent[0].request).toMatchObject({ name: "First" });
      expect(tryToLeave("/alerts")).toBe(true);
    });

    it("leaves nothing to save when there was none", async () => {
      const saving = slowSave();
      openRule(RULE_ID);
      await render(RuleEditorPage, {});
      await name().fill("First");
      await save().click();
      await expect.poll(() => saving.sent.length).toBe(1);
      saving.answer();

      await expect.element(page.getByRole("button", { name: "Save" })).toBeDisabled();
      expect(tryToLeave("/alerts")).toBe(false);
    });

    it("counts a limit of a rule with more than one condition", async () => {
      rule = {
        ...original,
        conditionType: "composite",
        conditionParams: { operator: "or", conditions: [threshold(70), threshold(60)] },
      } as unknown as AlertRuleResponse;
      const saving = slowSave();
      openRule(RULE_ID);
      await render(RuleEditorPage, {});
      const limit = page.getByRole("spinbutton", { name: "Value" }).first();
      await limit.fill("65");
      await save().click();
      await expect.poll(() => saving.sent.length).toBe(1);

      await limit.fill("55");
      saving.answer();

      await expect.element(save()).toBeEnabled();
      expect(JSON.stringify(saving.sent[0].request.conditionParams)).toContain("65");
      await save().click();
      await expect.poll(() => saving.sent.length).toBe(2);
      expect(JSON.stringify(saving.sent[1].request.conditionParams)).toContain("55");
    });

    it("does not show its refusal on another rule", async () => {
      let refuse = () => {};
      refusal.update = () =>
        new Promise((_, reject) => (refuse = () => reject(new Error("network down"))));
      openRule(RULE_ID);
      await render(RuleEditorPage, {});
      await name().fill("First");
      await save().click();
      await expect.element(save()).toBeDisabled();

      openRule(OTHER_RULE_ID);
      await expect.element(name()).toHaveValue("Other rule");
      await name().fill("Edited");
      const said = vi.spyOn(toast, "error");
      refuse();

      await expect
        .poll(() => said.mock.calls)
        .toEqual([["First: Failed to save the alert rule. Try again."]]);
      await expect.element(save()).toBeEnabled();
      expect(page.getByText(/Failed to save the alert rule/).elements()).toHaveLength(0);
    });

    it("does not mark another rule as saved", async () => {
      const saving = slowSave();
      openRule(RULE_ID);
      await render(RuleEditorPage, {});
      await name().fill("First");
      await save().click();
      await expect.poll(() => saving.sent.length).toBe(1);

      openRule(OTHER_RULE_ID);
      await expect.element(name()).toHaveValue("Other rule");
      saving.answer();
      await vi.waitFor(() => expect(tryToLeave("/alerts")).toBe(false));
      await new Promise((done) => setTimeout(done, 50));
      expect(tryToLeave("/alerts")).toBe(false);
      await expect.element(save()).toBeDisabled();
    });
  });

  describe("the channels after a save", () => {
    const SITE = "https://example.test/hook";
    const webhook = (over: object = {}) => ({
      id: "c-old",
      channelType: "webhook",
      destination: SITE,
      state: "active",
      typedIn: true,
      ...over,
    });
    const save = () => page.getByRole("button", { name: "Save", exact: true });
    const url = () => page.getByLabelText("Webhook URL");
    const keep = () => page.getByRole("button", { name: "Keep this channel" });
    const bodies: { channels: { destination?: string; secret?: string }[] }[] = [];

    /** Answers every save with `channels`, as the server does with what it stored. */
    function answerWith(...channels: object[]) {
      bodies.length = 0;
      refusal.update = (input) => {
        bodies.push((input as { request: (typeof bodies)[number] }).request);
        return Promise.resolve({ ...rule, channels });
      };
    }

    async function open(...channels: object[]) {
      rule = { ...original, channels } as unknown as AlertRuleResponse;
      openRule(RULE_ID);
      await render(RuleEditorPage, {});
      await expect.element(page.getByLabelText("Name", { exact: true })).toBeVisible();
    }

    it("shows that a channel removed and added again is stopped, and keeps it by its new id", async () => {
      answerWith(webhook({ id: "c-new", state: "stopped" }));
      const kept = vi.fn().mockResolvedValue({ channels: [webhook({ id: "c-new" })] });
      refusal.keep = kept;
      await open(webhook({ state: "stopped" }));
      await page.getByRole("button", { name: "Remove channel" }).click();
      await page.getByRole("button", { name: "Add channel" }).click();
      await page.getByRole("menuitem", { name: /Webhook/ }).click();
      await url().fill(SITE);
      expect(keep().elements()).toHaveLength(0);

      await save().click();

      await expect.element(page.getByTestId("channel-state")).toBeVisible();
      await keep().click();
      expect(kept).toHaveBeenCalledWith({ ruleId: RULE_ID, channelId: "c-new" });
      await expect.element(page.getByTestId("channel-state")).not.toBeInTheDocument();
    });

    it.each([
      ["kept", () => Promise.resolve({ channels: [webhook()] })],
      ["not kept", () => Promise.reject(new Error("network down"))],
    ])("lets no save start until a channel is %s", async (_, outcome) => {
      answerWith(webhook());
      let finish = () => {};
      refusal.keep = () => new Promise<void>((resolve) => (finish = resolve)).then(outcome);
      await open(webhook({ state: "stopped" }));
      await page.getByLabelText("Name", { exact: true }).fill("First");
      await expect.element(save()).toBeEnabled();

      await keep().click();
      await expect.element(save()).toBeDisabled();

      finish();
      await expect.element(save()).toBeEnabled();
    });

    it("keeps one channel at a time, so that no older answer comes last", async () => {
      refusal.keep = () => new Promise(() => {});
      await open(
        webhook({ state: "stopped" }),
        webhook({ id: "c-2", destination: "https://example.test/2", state: "stopped" })
      );

      await keep().first().click();

      await expect.element(keep().nth(1)).toBeDisabled();
    });

    it("saves the removal of a secret that was cleared while the save that stored it ran", async () => {
      let answer = () => {};
      const sent: (typeof bodies)[number][] = [];
      refusal.update = (input) => {
        sent.push((input as { request: (typeof bodies)[number] }).request);
        return new Promise((resolve) => {
          answer = () => resolve({ ...rule, channels: [webhook({ hasSecret: true })] });
        });
      };
      await open(webhook());
      const secret = page.getByLabelText("Signing secret (optional)");
      await secret.fill("typed");
      await save().click();
      await expect.poll(() => sent.length).toBe(1);
      await secret.fill("");
      answer();

      await expect.element(save()).toBeEnabled();
      await expect.element(secret).toHaveAttribute("placeholder", "Shared with your receiver");
      await save().click();
      await expect.poll(() => sent.length).toBe(2);
      expect(sent.map((body) => body.channels[0].secret)).toEqual(["typed", ""]);
    });

    it("no longer calls an address stopped that was saved over", async () => {
      answerWith(webhook({ id: "c-new", destination: "https://example.test/other" }));
      await open(webhook({ state: "stopped" }));
      await url().fill("https://example.test/other");
      await save().click();
      await expect.element(save()).toBeDisabled();

      await url().fill(SITE);

      await expect.element(save()).toBeEnabled();
      expect(page.getByTestId("channel-state").elements()).toHaveLength(0);
    });

    it("sends an in-app channel of a member who left to its new recipient in the next save", async () => {
      const me = "33333333-3333-3333-3333-333333333333";
      const inApp = { id: "c1", channelType: "in_app", destination: OTHER_RULE_ID };
      answerWith({ ...inApp, destination: me, recipient: { subjectId: me, canReceive: true } });
      await open({ ...inApp, state: "no_recipient", recipient: { canReceive: false } });
      await page.getByLabelText("Name", { exact: true }).fill("First");
      await save().click();
      await expect.element(save()).toBeDisabled();

      await page.getByLabelText("Name", { exact: true }).fill("Second");
      await save().click();

      await expect.poll(() => bodies.length).toBe(2);
      expect(bodies[1].channels[0].destination).toBe(me);
    });

    it("keeps text typed while the save ran, and has nothing more to save without it", async () => {
      let answer = () => {};
      refusal.update = () =>
        new Promise(
          (resolve) => (answer = () => resolve({ ...rule, channels: [webhook({ id: "c-new" })] }))
        );
      await open(webhook());
      await page.getByLabelText("Name", { exact: true }).fill("First");
      await save().click();
      await expect.element(save()).toBeDisabled();
      await page.getByLabelText("Description").fill("Typed later");
      await page.getByLabelText("Label (optional)").fill("Work");
      answer();

      await expect.element(save()).toBeEnabled();
      await expect.element(page.getByLabelText("Description")).toHaveValue("Typed later");
      await expect.element(page.getByLabelText("Label (optional)")).toHaveValue("Work");
      await page.getByLabelText("Description").fill("");
      await page.getByLabelText("Label (optional)").fill("");
      await expect.element(save()).toBeDisabled();
    });

    it("keeps the secret of a webhook whose address is changed and typed back", async () => {
      answerWith(webhook({ hasSecret: true }));
      await open(webhook({ hasSecret: true }));
      const secret = page.getByLabelText("Signing secret (optional)");
      await url().fill("https://example.test/other");
      await expect.element(secret).toHaveAttribute("placeholder", "Shared with your receiver");
      await url().fill(SITE);
      await expect.element(secret).toHaveAttribute("placeholder", "Saved. Type to replace");
      await page.getByLabelText("Name", { exact: true }).fill("First");

      await save().click();

      await expect.poll(() => bodies.length).toBe(1);
      expect(bodies[0].channels[0].secret).toBeUndefined();
    });
  });

  it.each<[string, () => Promise<void>, object]>([
    [
      "Do Not Disturb is let through",
      () => page.getByRole("checkbox", { name: "Also alert during Do Not Disturb" }).click(),
      { allowThroughDnd: true },
    ],
    [
      "the rule is made critical",
      async () => {
        await page.getByLabelText("Severity").click();
        await page.getByRole("option", { name: "Critical" }).click();
      },
      { severity: "critical" },
    ],
  ])("checks the history again when %s", async (_, change, asked) => {
    openRule(RULE_ID);
    await render(RuleEditorPage, {});
    await expect.poll(() => refusal.searched.length).toBe(1);

    await change();

    await expect.poll(() => refusal.searched.length, { timeout: 5000 }).toBe(2);
    expect(refusal.searched[1]).toMatchObject({ rule: asked });
  });

  it("does not check the history again for a new name", async () => {
    openRule(RULE_ID);
    await render(RuleEditorPage, {});
    await expect.poll(() => refusal.searched.length).toBe(1);

    await page.getByLabelText("Name", { exact: true }).fill("Another name");
    await new Promise((done) => setTimeout(done, 1200));

    expect(refusal.searched).toHaveLength(1);
  });

  describe("in New York", () => {
    beforeEach(() =>
      cdp().send("Emulation.setTimezoneOverride", { timezoneId: "America/New_York" })
    );
    afterEach(() => cdp().send("Emulation.setTimezoneOverride", { timezoneId: "" }));

    it.each(["2026-03-05T02:00:00Z", new Date("2026-03-05T02:00:00Z")])(
      "replays the day the row shows for %s",
      async (startedAt) => {
        history = { items: [{ id: "h1", startedAt }], totalCount: 1 };
        openRule(RULE_ID);
        await render(RuleEditorPage, {});

        const past = page.getByTitle("Replay this day");
        await expect.element(past).toMatchTextContent(/Mar 4/);
        await past.click();

        await expect.poll(() => refusal.replayed.length).toBe(1);
        expect(refusal.replayed[0]).toMatchObject({ date: "2026-03-04" });
      }
    );
  });

  it("keeps the smart snooze minutes when the field is emptied", async () => {
    openRule(RULE_ID);
    await render(RuleEditorPage, {});
    await page.getByRole("switch", { name: "Enable smart snooze" }).click();
    const minutes = page.getByLabelText("Extend by (minutes)");
    await minutes.fill("20");

    await minutes.fill("");
    (minutes.element() as HTMLInputElement).blur();

    await expect.element(minutes).toHaveValue(20);
  });

  it.each([
    ["info", 1],
    ["warning", 1],
    ["critical", 0],
  ])(
    "offers the choice to pass Do Not Disturb to info and warning alerts only: %s",
    async (severity, offered) => {
      rule = { ...original, severity } as unknown as AlertRuleResponse;
      openRule(RULE_ID);

      await render(RuleEditorPage, {});

      await expect.element(page.getByLabelText("Severity")).toBeVisible();
      expect(
        page.getByRole("checkbox", { name: "Also alert during Do Not Disturb" }).elements()
      ).toHaveLength(offered);
    }
  );

  // A seeded condition replaced the engine's own rule (extend only while glucose moves back
  // toward range) with one the person did not choose: a low alert kept snoozing while falling.
  it("switches smart snooze on with no condition of its own", async () => {
    openRule(RULE_ID);

    await render(RuleEditorPage, {});

    await page.getByRole("switch", { name: "Enable smart snooze" }).click();

    const card = page.getByTestId("alert-smart-snooze-card");
    await expect.element(card.getByTestId("smart-snooze-default")).toBeVisible();
    await expect.element(card.getByTestId("alert-condition-row")).not.toBeInTheDocument();
  });

  it("names the comparison of a condition in words", async () => {
    openRule(RULE_ID);

    await render(RuleEditorPage, {});

    const row = page.getByTestId("alert-condition-card").getByTestId("alert-condition-row");
    await expect
      .element(row.getByRole("button", { name: "Comparison" }))
      .toMatchTextContent("less than");
  });

  it("warns that an urgent low sends its first alert only through the relay", async () => {
    relay.requirement = "non_relay_first";
    rule = {
      ...original,
      severity: "critical",
      renotify: { intervalMinutes: 10, steps: [{ after: 1, level: 1 }] },
      channels: [
        { id: "c1", channelType: "discord_channel", destination: "1234567890123456789" },
        {
          id: "c2",
          channelType: "webhook",
          destination: "https://example.test/hook",
          fromLevel: 1,
        },
      ],
    } as unknown as AlertRuleResponse;
    openRule(RULE_ID);

    await render(RuleEditorPage, {});

    await expect
      .element(page.getByTestId("relay-non-relay-first"))
      .toMatchTextContent("An urgent low alert needs a channel that does not use Nocturne Relay.");
  });

  it("names the permission that a save needs by its label", async () => {
    refusal.update = () =>
      Promise.reject({
        status: 403,
        body: { message: "English", code: "rule_data_unreadable", scopes: ["devices.read"] },
      });
    openRule(RULE_ID);

    await render(RuleEditorPage, {});
    await page.getByLabelText("Name", { exact: true }).fill("Night low");
    await page.getByRole("button", { name: "Save" }).click();

    await expect
      .element(page.getByText(/you need the permission “View device status”/))
      .toBeVisible();
  });

  describe("a save refused over the repeat interval", () => {
    const sentence = () => "The minutes between alerts must be a whole number from 3 to 30.";

    it("shows the sentence beside the interval field until the interval changes", async () => {
      settingOptions = TIGHT_ALERT_SETTING_OPTIONS;
      rule = {
        ...original,
        renotify: { intervalMinutes: 10, steps: [] },
      } as unknown as AlertRuleResponse;
      refusal.update = () =>
        Promise.reject({
          status: 400,
          body: {
            message: "The rule cannot be saved.",
            issues: [
              {
                scope: "renotify",
                path: "renotify",
                reason: "out_of_range",
                field: "interval_minutes",
              },
            ],
          },
        });
      openRule(RULE_ID);

      await render(RuleEditorPage, {});

      const interval = page.getByLabelText("Minutes between alerts");
      await expect.element(interval).toBeVisible();
      await expect.element(interval).not.toHaveAttribute("aria-invalid", "true");
      await page.getByLabelText("Name").fill("Night low");
      await page.getByRole("button", { name: "Save" }).click();

      await expect.element(interval).toHaveAttribute("aria-invalid", "true");
      await expect.element(interval).toHaveAccessibleDescription(sentence());

      await interval.fill("11");
      await expect.element(interval).toHaveAttribute("aria-invalid", "false");
    });

    it("is not shown beside another rule that has the same interval", async () => {
      settingOptions = TIGHT_ALERT_SETTING_OPTIONS;
      const renotify = { intervalMinutes: 10, steps: [] };
      rule = { ...original, renotify } as unknown as AlertRuleResponse;
      otherRule = {
        ...originalOther,
        renotify,
      } as unknown as AlertRuleResponse;
      refusal.update = () =>
        Promise.reject({
          status: 400,
          body: {
            message: "The rule cannot be saved.",
            issues: [
              {
                scope: "renotify",
                path: "renotify",
                reason: "out_of_range",
                field: "interval_minutes",
              },
            ],
          },
        });
      openRule(RULE_ID);

      await render(RuleEditorPage, {});

      const interval = page.getByLabelText("Minutes between alerts");
      await expect.element(interval).toBeVisible();
      await page.getByLabelText("Name").fill("Night low");
      await page.getByRole("button", { name: "Save" }).click();
      await expect.element(interval).toHaveAttribute("aria-invalid", "true");

      openRule(OTHER_RULE_ID);

      await expect.element(page.getByLabelText("Name")).toHaveValue("Other rule");
      await expect.element(interval).toHaveAttribute("aria-invalid", "false");
    });
  });

  describe("for a reader who cannot change the rule", () => {
    it("shows the rule, says why it cannot be changed, and offers no change", async () => {
      openRule(RULE_ID, ["alerts.read"]);

      await render(RuleEditorPage, {});

      await expect.element(page.getByLabelText("Name")).toHaveValue("Nighttime low");
      await expect.element(page.getByLabelText("Name")).toBeDisabled();
      await expect.element(page.getByTestId("alert-enabled")).toBeDisabled();
      await expect.element(page.getByRole("button", { name: "Add channel" })).toBeDisabled();
      await expect
        .element(page.getByTestId("rule-read-only"))
        .toMatchTextContent("You can see this alert but you cannot change it.");
      await expect
        .element(page.getByTestId("alert-rule-fields"))
        .toHaveAccessibleDescription(/^You can see this alert but you cannot change it\./);
      for (const name of ["Save", "Delete", "Send a test alert"])
        expect(page.getByRole("button", { name, exact: true }).elements()).toHaveLength(0);
    });

    it("leaves the replay usable and the Advanced section open to read", async () => {
      openRule(RULE_ID, ["alerts.read"]);

      await render(RuleEditorPage, {});

      await expect.element(page.getByRole("button", { name: "Replay a past day" })).toBeEnabled();
      await expect
        .element(page.getByLabelText("Minutes until a glucose reading counts as missing"))
        .toBeVisible();
      expect(page.getByText(/Leave the field empty/).elements()).toHaveLength(0);
    });

    it("shows no channel for a rule that has none", async () => {
      openRule(RULE_ID, ["alerts.read"]);

      await render(RuleEditorPage, {});

      await expect.element(page.getByText("No channels configured")).toBeVisible();
      expect(page.getByTestId("in-app-recipient-trigger").elements()).toHaveLength(0);
    });

    it("shows no address of a channel, and warns of a replaced alert's other channel", async () => {
      const webhook = (id: string, sameDestinationId: string) => ({
        id,
        channelType: "webhook",
        destinationLabel: `Site ${id}`,
        sameDestinationId,
      });
      otherRule = {
        ...originalOther,
        supersededBySeverities: ["critical", "warning", "info"],
        channels: [webhook("other", "place-b")],
      } as unknown as AlertRuleResponse;
      rule = {
        ...original,
        supersedes: [OTHER_RULE_ID],
        channels: [webhook("own", "place-a")],
      } as unknown as AlertRuleResponse;
      rules = [rule, otherRule];
      openRule(RULE_ID, ["alerts.read"]);

      await render(RuleEditorPage, {});

      await expect.element(page.getByLabelText("Label (optional)")).toHaveValue("Site own");
      expect(page.getByLabelText("Webhook URL").elements()).toHaveLength(0);
      expect(page.getByText(/is required/).elements()).toHaveLength(0);
      await expect
        .element(page.getByTestId("alert-supersedes-channels"))
        .toMatchTextContent("Webhook");
    });

    it("does not restrict a reader who can change it", async () => {
      openRule(RULE_ID);

      await render(RuleEditorPage, {});

      await expect.element(page.getByLabelText("Name")).toBeEnabled();
      await expect.element(page.getByRole("button", { name: "Delete" })).toBeVisible();
      expect(page.getByTestId("rule-read-only").elements()).toHaveLength(0);
    });
  });

  describe("a rule that needs a review", () => {
    const missingValue = { path: "threshold", reason: "field_missing", field: "value" };
    const review = () => page.getByRole("region", { name: "Needs review" });
    const save = () => page.getByRole("button", { name: "Save" });

    function store(id: string, fields: Partial<AlertRuleResponse>) {
      stored.set(id, { ...original, id, ...fields });
    }

    it("says what is wrong and what to do to a reader who can change it", async () => {
      store(RULE_ID, {
        isEnabled: false,
        reviewReasons: ["condition_type_unrecognized"],
        conditionIssues: [missingValue],
      });
      openRule(RULE_ID);

      render(RuleEditorPage, {});

      await expect
        .element(review())
        .toMatchTextContent(
          "Nocturne does not know the condition type of this rule, so the rule does not run. Edit its conditions and save it. A condition is missing a setting it needs. Fill it in and save again."
        );
      await expect
        .element(review().getByRole("heading", { name: "Needs review", level: 2 }))
        .toBeVisible();
      await expect.element(page.getByTestId("alert-enabled")).not.toBeChecked();
      expect(review().element().closest('[role="alert"]')).toBeNull();
    });

    it("says only what is wrong to a reader who cannot change it", async () => {
      store(RULE_ID, {
        reviewReasons: ["condition_type_unrecognized"],
        conditionIssues: [missingValue],
      });
      openRule(RULE_ID, ["alerts.read"]);

      render(RuleEditorPage, {});

      await expect
        .element(review())
        .toMatchTextContent(
          "Nocturne does not know the condition type of this rule, so the rule does not run. A condition is missing a setting it needs."
        );
      expect(page.getByText(/Edit its conditions|Fill it in/).elements()).toHaveLength(0);
    });

    it("shows nothing for a rule with nothing to review", async () => {
      openRule(RULE_ID);

      render(RuleEditorPage, {});

      await expect.element(page.getByLabelText("Name")).toBeVisible();
      expect(page.getByTestId("rule-review").elements()).toHaveLength(0);
    });

    it("can be saved after a check without a change, which removes the text", async () => {
      store(RULE_ID, { reviewReasons: ["severity_unrecognized"] });
      const update = vi.fn(async (_input: unknown) => store(RULE_ID, {}));
      refusal.update = update;
      openRule(RULE_ID);

      render(RuleEditorPage, {});

      await expect.element(review()).toBeVisible();
      await expect.element(save()).toBeEnabled();
      await save().click();

      await expect.element(page.getByTestId("rule-review")).not.toBeInTheDocument();
      expect(update).toHaveBeenCalledOnce();
      expect(update.mock.calls[0][0]).toMatchObject({
        id: RULE_ID,
        request: { name: "Nighttime low" },
      });
      await expect.element(save()).toBeDisabled();
    });

    it("cannot be saved without a change when the text asks for an edit", async () => {
      store(RULE_ID, { reviewReasons: ["condition_type_unrecognized"] });
      openRule(RULE_ID);

      render(RuleEditorPage, {});

      await expect.element(review()).toBeVisible();
      await expect.element(page.getByLabelText("Name")).toHaveValue("Nighttime low");
      await expect.element(save()).toBeDisabled();
    });

    const blocked = () => page.getByText(/You cannot save this rule until/);
    const value = () =>
      page.getByTestId("alert-condition-card").getByRole("spinbutton", { name: "Value" });

    function storeStandIn() {
      store(RULE_ID, {
        conditionParams: { schema_version: 2, unknown: true },
        reviewReasons: ["condition_type_unrecognized"],
      });
    }

    it("cannot be saved with a stand-in condition after an edit of only the name", async () => {
      storeStandIn();
      const update = vi.fn(async (_input: unknown) => store(RULE_ID, {}));
      refusal.update = update;
      openRule(RULE_ID);

      render(RuleEditorPage, {});

      await page.getByLabelText("Name").fill("Night low");
      await expect.element(page.getByRole("heading", { name: "Night low" })).toBeVisible();
      await expect.element(save()).toBeDisabled();
      await expect.element(blocked()).toBeVisible();
      await expect
        .element(save())
        .toHaveAccessibleDescription(/^You cannot save this rule until you change its conditions,/);

      await value().fill("80");
      await expect.element(blocked()).not.toBeInTheDocument();
      await save().click();
      await vi.waitFor(() => expect(update).toHaveBeenCalledOnce());
      expect(update.mock.calls[0][0]).toMatchObject({
        request: { name: "Night low", conditionParams: { value: 80 } },
      });
      await expect.element(save()).toBeDisabled();
    });

    it("can be saved with the condition the form held after the person sets it again", async () => {
      storeStandIn();
      openRule(RULE_ID);

      render(RuleEditorPage, {});

      const field = value();
      await expect.element(field).toBeVisible();
      const held = (field.element() as HTMLInputElement).value;
      await field.fill("90");
      await field.fill(held);

      await expect.element(save()).toBeEnabled();
      expect(blocked().elements()).toHaveLength(0);
    });

    it("cannot be saved until the threshold that is not plausible differs", async () => {
      store(RULE_ID, {
        conditionParams: { operator: "<", value: 5 },
        reviewReasons: ["legacy_threshold_implausible"],
      });
      openRule(RULE_ID);

      render(RuleEditorPage, {});

      await page.getByLabelText("Name").fill("Night low");
      await expect.element(save()).toBeDisabled();
      await expect
        .element(blocked())
        .toMatchTextContent(
          "You cannot save this rule until you correct each glucose threshold that is missing or too low."
        );

      await value().fill("70");
      await expect.element(save()).toBeEnabled();
      await value().fill("5");
      await expect.element(save()).toBeDisabled();
    });

    it("cannot be saved with smart snooze conditions in an old format until they change", async () => {
      store(RULE_ID, {
        clientConfiguration: { snooze: { smartSnooze: true, conditions: "old" } },
        conditionIssues: [{ scope: "snooze", path: "snooze", reason: "unsupported_schema" }],
      } as unknown as Partial<AlertRuleResponse>);
      openRule(RULE_ID);

      render(RuleEditorPage, {});

      await page.getByLabelText("Name").fill("Night low");
      await value().fill("80");
      await expect.element(save()).toBeDisabled();
      await expect.element(blocked()).toMatchTextContent("smart snooze conditions");

      const enabled = page.getByRole("switch", { name: "Enable smart snooze" });
      await enabled.click();
      await expect.element(save()).toBeEnabled();
      await enabled.click();
      await expect.element(save()).toBeDisabled();
      await page.getByRole("button", { name: "Set your own conditions" }).click();
      await expect.element(blocked()).toMatchTextContent("smart snooze conditions");
    });

    it("still cannot save a stand-in when another person repairs the rule meanwhile", async () => {
      storeStandIn();
      openRule(RULE_ID);

      render(RuleEditorPage, {});

      await page.getByLabelText("Name").fill("Night low");
      await expect.element(save()).toBeDisabled();
      store(RULE_ID, {});

      await expect
        .element(page.getByText(/does not know the condition type/))
        .not.toBeInTheDocument();
      await expect.element(blocked()).toBeVisible();
      await expect.element(save()).toBeDisabled();
    });

    it("does not block another rule that has nothing to change", async () => {
      storeStandIn();
      openRule(RULE_ID);

      render(RuleEditorPage, {});

      await expect.element(blocked()).toBeVisible();
      openRule(OTHER_RULE_ID);

      await expect.element(page.getByLabelText("Name")).toHaveValue("Other rule");
      expect(blocked().elements()).toHaveLength(0);
      await page.getByLabelText("Name").fill("Day low");
      await expect.element(save()).toBeEnabled();
    });

    it("says every reason, and needs an edit when one of them does", async () => {
      store(RULE_ID, { reviewReasons: ["severity_unrecognized", "legacy_threshold_implausible"] });
      openRule(RULE_ID);

      render(RuleEditorPage, {});

      await expect.element(review()).toMatchTextContent("Check its severity and save it.");
      await expect.element(review()).toMatchTextContent("Correct its threshold and save it.");
      await expect.element(page.getByLabelText("Name")).toHaveValue("Nighttime low");
      await expect.element(save()).toBeDisabled();
    });

    it("keeps the text below the error of a refused save", async () => {
      store(RULE_ID, { reviewReasons: ["severity_unrecognized"] });
      openRule(RULE_ID);

      render(RuleEditorPage, {});

      await save().click();

      const error = page.getByText("Failed to save the alert rule. Try again.");
      await expect.element(error).toBeVisible();
      await expect.element(review()).toBeVisible();
      expect(
        error.element().compareDocumentPosition(review().element()) &
          Node.DOCUMENT_POSITION_FOLLOWING
      ).toBeTruthy();
    });

    it("shows what is still wrong after a save", async () => {
      store(RULE_ID, {
        reviewReasons: ["legacy_condition_converted"],
        conditionIssues: [missingValue],
      });
      refusal.update = async () => store(RULE_ID, { conditionIssues: [missingValue] });
      openRule(RULE_ID);

      render(RuleEditorPage, {});

      await expect.element(review()).toMatchTextContent("Nocturne converted it.");
      await value().fill("80");
      await save().click();

      await expect.element(review()).not.toMatchTextContent("Nocturne converted it.");
      await expect
        .element(review())
        .toMatchTextContent(
          "A condition is missing a setting it needs. Fill it in and save again."
        );
    });

    it("does not show the text of one rule on another rule", async () => {
      store(RULE_ID, { reviewReasons: ["severity_unrecognized"] });
      openRule(RULE_ID);

      render(RuleEditorPage, {});

      await expect.element(review()).toBeVisible();
      openRule(OTHER_RULE_ID);

      await expect.element(page.getByLabelText("Name")).toHaveValue("Other rule");
      expect(page.getByTestId("rule-review").elements()).toHaveLength(0);
    });
  });

  describe("a state with no recorded end", () => {
    const start = Date.now() - 30 * 3_600_000;
    const exercise = {
      id: "span-1",
      category: "Exercise",
      startMills: start,
      endUnknown: true,
      canEnd: true,
    };
    const region = () => page.getByRole("region", { name: "States with no recorded end" });

    function openRuleReading(category: string, state?: string) {
      stored.set(RULE_ID, {
        ...original,
        conditionType: "composite",
        conditionParams: {
          schema_version: 2,
          operator: "and",
          conditions: [
            { type: "threshold", threshold: { operator: "<", value: 70 } },
            {
              type: "not",
              not: {
                child: {
                  type: "state_span_active",
                  state_span_active: { category, state, is_active: true },
                },
              },
            },
          ],
        },
      } as unknown as AlertRuleResponse);
      openRule(RULE_ID);
    }

    const localInput = (mills: number) => {
      const at = new Date(mills);
      return new Date(mills - at.getTimezoneOffset() * 60_000).toISOString().slice(0, 16);
    };

    it("gets an end on the page of a rule that reads it", async () => {
      openStates.current = [exercise];
      const update = vi.fn(async (_input: unknown) => {
        openStates.current = [];
      });
      refusal.update = update;
      openRuleReading("Exercise");

      render(RuleEditorPage, {});

      await expect
        .element(region())
        .toMatchTextContent("Nocturne does not know if this state is still active");
      await region()
        .getByRole("button", { name: /^Set an end for Exercise/ })
        .click();
      const field = page.getByLabelText("End of the state");
      const save = page.getByRole("button", { name: "Save end" });
      await expect.element(save).toBeDisabled();
      await field.fill(localInput(start - 3_600_000));
      await expect.element(field).toHaveAccessibleDescription("The end must be after the start.");
      await field.fill(localInput(Date.now() + 3_600_000));
      await expect.element(save).toBeDisabled();

      const end = localInput(start + 3_600_000);
      await field.fill(end);
      await save.click();

      await expect.element(page.getByTestId("open-states")).not.toBeInTheDocument();
      expect(update).toHaveBeenCalledExactlyOnceWith({
        id: "span-1",
        request: { endMills: new Date(end).getTime() },
      });
    });

    it("names the permission to a reader who cannot end it", async () => {
      openStates.current = [{ ...exercise, canEnd: false }];
      openRuleReading("Exercise");

      render(RuleEditorPage, {});

      await expect.element(region()).toMatchTextContent("treatments.readwrite");
      expect(page.getByRole("button", { name: /Set an end/ }).elements()).toHaveLength(0);
    });

    it("is not shown for a rule that reads another category or state", async () => {
      openStates.current = [
        { ...exercise, state: "Yoga" },
        { ...exercise, id: "span-2", category: "PumpConnectivity", state: "Lost" },
      ];
      openRuleReading("Exercise", "Running");

      render(RuleEditorPage, {});

      await expect.element(page.getByLabelText("Name")).toHaveValue("Nighttime low");
      expect(page.getByTestId("open-states").elements()).toHaveLength(0);
    });
  });

  it("offers to keep a stopped channel only while its stored destination is in the field", async () => {
    rule = {
      ...original,
      channels: [
        {
          id: "c0",
          channelType: "webhook",
          destination: "https://example.test/a",
          state: "stopped",
          typedIn: true,
          sortOrder: 0,
        },
      ],
    } as unknown as AlertRuleResponse;
    openRule(RULE_ID);

    render(RuleEditorPage, {});

    const field = page.getByRole("textbox", { name: "Webhook URL" });
    const keep = page.getByRole("button", { name: "Keep this channel" });
    await expect.element(keep).toBeVisible();

    await field.fill("https://example.test/b");
    await expect.element(keep).not.toBeInTheDocument();
    expect(page.getByTestId("channel-state").elements()).toHaveLength(0);

    await field.fill("https://example.test/a");
    await expect.element(keep).toBeVisible();
    await expect
      .element(page.getByTestId("channel-state"))
      .toHaveTextContent("This channel has stopped.");
  });

  it("adds no channel to a rule that has none when another field is saved", async () => {
    const update = vi.fn((_input: unknown) => Promise.resolve());
    refusal.update = update;
    openRule(RULE_ID);

    await render(RuleEditorPage, {});

    await expect.element(page.getByText("Add at least one to receive this alert.")).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Save" })).toBeDisabled();
    await page.getByLabelText("Name").fill("Night low");
    await page.getByRole("button", { name: "Save" }).click();

    await vi.waitFor(() => expect(update).toHaveBeenCalledOnce());
    expect(update.mock.calls[0][0]).toMatchObject({ request: { channels: [] } });
  });

  describe("the last rule that covers low glucose", () => {
    const warning = () => page.getByText(/No alert for low glucose will remain/);

    it("asks before deleting it", async () => {
      rule = lastCover;
      const removed = vi.fn(() => Promise.resolve());
      refusal.remove = removed;
      openRule(RULE_ID);

      await render(RuleEditorPage, {});

      await expect.element(page.getByRole("heading", { name: "Nighttime low" })).toBeVisible();
      await page.getByRole("button", { name: "Delete" }).click();

      await expect.element(warning()).toBeVisible();
      expect(removed).not.toHaveBeenCalled();

      await page.getByRole("button", { name: "Delete", exact: true }).nth(1).click();
      await vi.waitFor(() => expect(removed).toHaveBeenCalledOnce());
    });

    it("asks before saving it turned off", async () => {
      rule = lastCover;
      const saved = vi.fn(() => Promise.resolve());
      refusal.update = saved;
      openRule(RULE_ID);

      await render(RuleEditorPage, {});

      const enabled = page.getByTestId("alert-enabled");
      await expect.element(enabled).toBeVisible();
      await enabled.click();
      await page.getByRole("button", { name: "Save" }).click();

      await expect.element(warning()).toBeVisible();
      expect(saved).not.toHaveBeenCalled();

      await page.getByRole("button", { name: "Disable", exact: true }).click();
      await vi.waitFor(() => expect(saved).toHaveBeenCalledOnce());
    });

    it("asks before turning off a rule that became the last cover when it was turned on here", async () => {
      rule = { ...lastCover, isEnabled: false, isLastLowCover: false };
      const saved = vi.fn(async () => {
        rule = lastCover;
      });
      refusal.update = saved;
      openRule(RULE_ID);

      await render(RuleEditorPage, {});

      const enabled = page.getByTestId("alert-enabled");
      const save = page.getByRole("button", { name: "Save" });
      await enabled.click();
      await save.click();
      await vi.waitFor(() => expect(saved).toHaveBeenCalledOnce());
      await expect.element(save).toBeDisabled();

      await enabled.click();
      await save.click();

      await expect.element(warning()).toBeVisible();
      expect(saved).toHaveBeenCalledOnce();
    });

    it("saves other changes to it without asking", async () => {
      rule = lastCover;
      const saved = vi.fn(() => Promise.resolve());
      refusal.update = saved;
      openRule(RULE_ID);

      await render(RuleEditorPage, {});

      const name = page.getByLabelText("Name");
      await expect.element(name).toBeVisible();
      await name.fill("Night low");
      await page.getByRole("button", { name: "Save" }).click();

      await vi.waitFor(() => expect(saved).toHaveBeenCalledOnce());
      await expect.element(warning()).not.toBeInTheDocument();
    });

    it("turns off a rule that is not the last cover without asking", async () => {
      const saved = vi.fn(() => Promise.resolve());
      refusal.update = saved;
      openRule(RULE_ID);

      await render(RuleEditorPage, {});

      const enabled = page.getByTestId("alert-enabled");
      await expect.element(enabled).toBeVisible();
      await enabled.click();
      await page.getByRole("button", { name: "Save" }).click();

      await vi.waitFor(() => expect(saved).toHaveBeenCalledOnce());
      await expect.element(warning()).not.toBeInTheDocument();
    });
  });
});

describe("the past alerts of a rule", () => {
  afterEach(() => {
    Object.assign(history, { items: [] });
  });

  it.each([
    { scopes: ["*"], links: 1 },
    { scopes: ["alerts.read", "glucose.read", "devices.read", "reports.read"], links: 0 },
  ])("link to Day in review for $scopes: $links", async ({ scopes, links }) => {
    const items = [{ id: "h1", severity: "warning", startedAt: "2026-02-03T12:00:00Z" }];
    Object.assign(history, { items });
    openRule(RULE_ID, scopes);
    await render(RuleEditorPage);

    await expect.element(page.getByTitle("Replay this day")).toBeVisible();
    expect(page.getByRole("link", { name: "Open day in review" }).elements()).toHaveLength(links);
  });
});

describe("past alerts that are not read", () => {
  beforeEach(() => openRule(RULE_ID));
  afterEach(() => {
    unreadHistory = undefined;
  });

  it("does not say that it is empty while it loads", async () => {
    unreadHistory = pendingQuery();
    await render(RuleEditorPage, {});

    await expect.element(page.getByRole("status", { name: "Loading" }).first()).toBeVisible();
    expect(page.getByText("This alert has not started yet").elements()).toHaveLength(0);
  });

  it("says that it could not be read after a failure", async () => {
    unreadHistory = remoteQueryError(new Error("no answer"));
    await render(RuleEditorPage, {});

    await expect
      .element(page.getByText("Could not load the past alerts. Reload the page to try again."))
      .toBeVisible();
    expect(page.getByText("This alert has not started yet").elements()).toHaveLength(0);
  });
});

describe("a mute that does not silence the rule", () => {
  it.each([
    [[DndScope.Lows], ["A mute of lows does not silence this rule."]],
    [
      [DndScope.Lows, DndScope.Highs],
      ["A mute of lows does not silence this rule.", "A mute of highs does not silence this rule."],
    ],
  ])("names %s", async (leftOnByMutes, lines) => {
    stored.set(RULE_ID, { ...rule, leftOnByMutes } as AlertRuleResponse);
    openRule(RULE_ID);
    await render(RuleEditorPage);

    const note = page.getByTestId("rule-left-on-by-mutes");
    for (const line of lines) await expect.element(note.getByText(line)).toBeInTheDocument();
    expect(note.getByRole("paragraph").elements()).toHaveLength(lines.length);
  });

  it("says nothing when there is none", async () => {
    stored.set(RULE_ID, { ...rule, leftOnByMutes: [] } as AlertRuleResponse);
    openRule(RULE_ID);
    await render(RuleEditorPage);

    await expect.element(page.getByTestId("alert-rule-fields")).toBeInTheDocument();
    expect(page.getByTestId("rule-left-on-by-mutes").elements()).toHaveLength(0);
  });
});
