import { describe, it, expect, vi, afterEach } from "vitest";
import {
  ALERT_SETTING_OPTIONS as limits,
  TIGHT_ALERT_SETTING_OPTIONS as tight,
} from "#lib/test-stubs/alert-setting-options.js";
import {
  browserTimeZone,
  CONDITION_SCHEMA_VERSION,
  defaultClientConfig,
  defaultPayload,
  nodeFromApi,
  nodeToApi,
  keepsStoredSecret,
  markChannelsSaved,
  markSaved,
  parseRule,
  applyChannelDestination,
  channelSecretToSave,
  buildBody,
  buildCreateBody,
  currentChannelState,
  freshnessIssue,
  isDestinationWithheld,
  isStoredChannel,
  renotifyIssue,
  toChannelDef,
  toChannelRequest,
  toReplayRule,
  parseChannelMetadata,
  validateChannels,
  type ChannelDef,
  type ConditionNode,
  type PredictedCondition,
  curveChoice,
  setCurveChoice,
  clearCurveChoice,
  ForecastCurve,
  AlertLimitFact,
  limitSource,
  setLimitSource,
  type ThresholdCondition,
  AlertWindowExtreme,
  marginedPayload,
  windowTally,
  setWindowTally,
  type GlucoseCountCondition,
} from "./types";
import {
  AlertChannelState,
  AlertConditionType,
  AlertRuleSeverity,
  ChannelType,
} from "@nocturne/api-client";
import type { AlertRuleChannelResponse, AlertRuleResponse } from "@nocturne/api-client";

describe("defaultClientConfig", () => {
  it("returns valid snooze defaults", () => {
    const config = defaultClientConfig();

    expect(config.snooze.defaultMinutes).toBe(15);
    expect(config.snooze.options).toEqual([5, 15, 30, 60]);
    // Mirrors the snooze policy defaults in the alert engine (lifecycle.rs).
    expect(config.snooze.maxCount).toBe(3);
    expect(config.snooze.smartSnooze).toBe(false);
    expect(config.snooze.smartSnoozeExtendMinutes).toBe(10);
  });
});

describe("defaultPayload", () => {
  it("returns a threshold node by default", () => {
    const node = defaultPayload("threshold");
    expect(node.type).toBe("threshold");
    expect(node.threshold).toEqual({ operator: "<", value: 70 });
  });

  it("starts the schema 2 kinds with an operator, a signed rate and whole minutes", () => {
    expect(defaultPayload("rate_of_change").rate_of_change).toEqual({ operator: "<", value: -3 });
    expect(defaultPayload("staleness").staleness).toEqual({ operator: ">=", minutes: 15 });
    expect(defaultPayload("site_age").site_age).toEqual({ operator: ">=", minutes: 72 * 60 });
    expect(defaultPayload("sensor_age").sensor_age).toEqual({
      operator: ">=",
      minutes: 10 * 24 * 60,
    });
  });

  it("starts the levels that run out as at most their limit", () => {
    expect(defaultPayload("reservoir").reservoir).toEqual({ operator: "<=", value: 10 });
    expect(defaultPayload("pump_battery").pump_battery).toEqual({ operator: "<=", value: 20 });
  });

  it("composite default has a single threshold child", () => {
    const node = defaultPayload("composite");
    expect(node.composite?.operator).toBe("and");
    expect(node.composite?.conditions).toHaveLength(1);
    expect(node.composite?.conditions[0].type).toBe("threshold");
  });

  it("time_of_day default carries the browser's resolved IANA timezone", () => {
    // The user picks "10am-2pm" on their device — they mean local wall-clock. Saving
    // the rule without a timezone made the backend interpret the window as UTC, firing
    // at the wrong hour for non-UTC users. The editor now stamps the browser tz at
    // creation time so the rule JSON is self-documenting on the wire.
    const node = defaultPayload("time_of_day");
    const expected = Intl.DateTimeFormat().resolvedOptions().timeZone;
    expect(node.time_of_day?.timezone).toBe(expected);
    expect(expected).toBeTruthy();
  });

  it("tracker_age default has an empty definition id, >= operator, and 0 minutes", () => {
    const node = defaultPayload("tracker_age");
    expect(node.type).toBe("tracker_age");
    expect(node.tracker_age).toEqual({
      tracker_definition_id: "",
      operator: ">=",
      minutes: 0,
    });
  });
});

describe("nodeFromApi / nodeToApi", () => {
  it("wraps API kind + payload into a ConditionNode", () => {
    const node = nodeFromApi("threshold", { operator: "<", value: 70 });
    // nodeFromApi stamps _uid for editor-side React-keying; assert ignoring it.
    expect(node).toMatchObject({
      type: "threshold",
      threshold: { operator: "<", value: 70 },
    });
    expect(node?._uid).toBeDefined();
  });

  it.each(["loop_stale", "loop_enaction_stale"] as const)(
    "keeps the stored comparison of %s, so a save stores the condition that was there",
    (kind) => {
      for (const operator of ["<", "<=", ">", ">="]) {
        const stored = { schema_version: 2, operator, minutes: 15 };
        const node = nodeFromApi(kind, stored);
        expect(node?.[kind]).toEqual({ operator, minutes: 15 });
      }
    }
  );

  it("returns null when kind or params are missing", () => {
    expect(nodeFromApi(undefined, {})).toBeNull();
    expect(nodeFromApi("threshold", null)).toBeNull();
  });

  it("nodeToApi extracts the kind-specific payload", () => {
    const result = nodeToApi({
      type: "threshold",
      threshold: { operator: ">", value: 180 },
    });
    expect(result).toEqual({
      conditionType: "threshold",
      conditionParams: { operator: ">", value: 180 },
    });
  });
});

describe("a limit from a fact", () => {
  it("reads a stored limit from a fact without giving it a number, so it saves as it was", () => {
    const state = parseRule({
      name: "Below target",
      conditionType: AlertConditionType.Threshold,
      conditionParams: { operator: "<", value_from: { fact: "target_low", offset: -10 } },
    });

    expect(buildBody(state).conditionParams).toEqual({
      schema_version: 2,
      operator: "<",
      value_from: { fact: "target_low", offset: -10 },
    });
  });

  it("takes a number or a fact, never both", () => {
    const p: ThresholdCondition = { operator: "<", value: 65 };

    setLimitSource(p, AlertLimitFact.TargetHigh, 70);
    expect(p).toEqual({
      operator: "<",
      value: undefined,
      value_from: { fact: "target_high", offset: undefined },
    });
    expect(limitSource(p)).toBe(AlertLimitFact.TargetHigh);

    setLimitSource(p, "value", 70);
    expect(p.value_from).toBeUndefined();
    expect(p.value).toBe(70);
    expect(limitSource(p)).toBe("value");
  });
});

describe("a changed limit", () => {
  it("keeps the offset entered when another fact takes the place of the first", () => {
    const p: ThresholdCondition = {
      operator: "<",
      value_from: { fact: AlertLimitFact.TargetLow, offset: 10 },
    };

    setLimitSource(p, AlertLimitFact.TargetHigh, 70);

    expect(p.value_from).toEqual({ fact: "target_high", offset: 10 });
  });
});

describe("supersedes", () => {
  it("keeps the stored rules a rule supersedes and saves them as they are", () => {
    const state = parseRule({
      name: "Urgent low",
      conditionType: AlertConditionType.Threshold,
      conditionParams: { operator: "<", value: 55 },
      supersedes: ["low-rule"],
    });

    expect(state.supersedes).toEqual(["low-rule"]);
    expect(buildBody(state).supersedes).toEqual(["low-rule"]);
  });

  it("starts a new rule with none", () => {
    expect(buildBody(parseRule(null)).supersedes).toEqual([]);
  });
});

describe("renotify", () => {
  const stored = {
    name: "Low",
    conditionType: AlertConditionType.Threshold,
    conditionParams: { operator: "<", value: 70 },
    renotify: { intervalMinutes: 10, steps: [{ after: 2, level: 1 }] },
    channels: [{ channelType: ChannelType.InApp, destination: "", fromLevel: 1 }],
  };

  it("keeps the stored repeat and each channel's level", () => {
    const body = buildBody(parseRule(stored));

    expect(body.renotify).toEqual(stored.renotify);
    expect(body.clearRenotify).toBeUndefined();
    expect(body.channels[0].fromLevel).toBe(1);
  });

  it("clears a stored repeat that is turned off, and every channel goes back to level 0", () => {
    const state = parseRule(stored);
    state.renotify = null;
    const body = buildBody(state);

    expect(body.renotify).toBeUndefined();
    expect(body.clearRenotify).toBe(true);
    expect(body.channels[0].fromLevel).toBe(0);
  });

  it("refuses repeat settings outside the limits the engine serves, before the save is sent", () => {
    const state = parseRule({
      ...stored,
      channels: [{ channelType: ChannelType.InApp, destination: "" }],
    });
    const { minRenotifyIntervalMinutes: minInterval, maxRenotifyIntervalMinutes: maxInterval } =
      limits;
    const range = `from ${minInterval} to ${maxInterval}`;
    expect(renotifyIssue(state, limits)).toBeNull();

    for (const minutes of [minInterval! - 1, maxInterval! + 1, 2.5]) {
      state.renotify = { intervalMinutes: minutes, steps: [] };
      expect(renotifyIssue(state, limits)).toBe(
        `The minutes between alerts must be a whole number ${range}.`
      );
    }
    for (const minutes of [minInterval!, maxInterval!]) {
      state.renotify = { intervalMinutes: minutes, steps: [] };
      expect(renotifyIssue(state, limits)).toBeNull();
    }
    state.renotify = {
      intervalMinutes: 10,
      steps: [
        { after: 2, level: 1 },
        { after: 2, level: 2 },
      ],
    };
    expect(renotifyIssue(state, limits)).toBe(
      "Each repeat step must start after more repeats than the step before it."
    );
    state.renotify = {
      intervalMinutes: 10,
      steps: [
        { after: 2, level: 2 },
        { after: 3, level: 2 },
      ],
    };
    expect(renotifyIssue(state, limits)).toBe(
      "Each repeat step must use a higher level than the step before it."
    );
    state.renotify = null;
    expect(renotifyIssue(state, limits)).toBeNull();
  });

  it("refuses more steps than the engine serves, and a level above the highest", () => {
    const state = parseRule({
      ...stored,
      channels: [{ channelType: ChannelType.InApp, destination: "" }],
    });
    const most = limits.maxRenotifySteps!;
    const steps = (n: number) =>
      Array.from({ length: n }, (_, i) => ({ after: i + 1, level: i + 1 }));

    state.renotify = { intervalMinutes: 10, steps: steps(most) };
    expect(renotifyIssue(state, limits)).toBeNull();
    state.renotify = { intervalMinutes: 10, steps: steps(most + 1) };
    expect(renotifyIssue(state, limits)).toBe(`An alert can have ${most} repeat steps at most.`);
    state.renotify = {
      intervalMinutes: 10,
      steps: [{ after: 1, level: limits.maxRenotifyLevel! + 1 }],
    };
    expect(renotifyIssue(state, limits)).toBe(
      `Each repeat step needs a level from ${limits.minRenotifyLevel} to ${limits.maxRenotifyLevel}.`
    );
  });

  it("holds a repeat to the limits it is given, not to fixed numbers", () => {
    const state = parseRule(stored);
    state.channels = [];
    const check = (intervalMinutes: number, steps: { after: number; level: number }[] = []) => {
      state.renotify = { intervalMinutes, steps };
      return renotifyIssue(state, tight);
    };
    const interval = "The minutes between alerts must be a whole number from 3 to 30.";
    const order = "Each repeat step must start after more repeats than the step before it.";
    const higher = "Each repeat step must use a higher level than the step before it.";
    const afterBound = "Each repeat step needs a whole number of repeats, 4 or more.";
    const levelBound = "Each repeat step needs a level from 2 to 4.";

    expect(check(2)).toBe(interval);
    expect(check(31)).toBe(interval);
    expect(check(3)).toBeNull();
    expect(check(30)).toBeNull();
    expect(
      check(10, [
        { after: 4, level: 2 },
        { after: 5, level: 4 },
      ])
    ).toBeNull();
    expect(
      check(10, [
        { after: 4, level: 2 },
        { after: 5, level: 3 },
        { after: 6, level: 4 },
      ])
    ).toBe("An alert can have 2 repeat steps at most.");
    expect(check(10, [{ after: 3, level: 2 }])).toBe(afterBound);
    expect(check(10, [{ after: 4, level: 1 }])).toBe(levelBound);
    expect(check(10, [{ after: 4, level: 5 }])).toBe(levelBound);
    expect(
      check(10, [
        { after: 4, level: 2 },
        { after: 4, level: 3 },
      ])
    ).toBe(order);
    expect(
      check(10, [
        { after: 4, level: 3 },
        { after: 5, level: 3 },
      ])
    ).toBe(higher);
  });

  it("says a single step is the most in the singular", () => {
    const state = parseRule(stored);
    state.channels = [];
    state.renotify = {
      intervalMinutes: 10,
      steps: [
        { after: 4, level: 2 },
        { after: 5, level: 3 },
      ],
    };

    expect(renotifyIssue(state, { ...tight, maxRenotifySteps: 1 })).toBe(
      "An alert can have 1 repeat step at most."
    );
  });

  it("leaves the bounds to the server until the limits have loaded", () => {
    const state = parseRule({
      ...stored,
      channels: [{ channelType: ChannelType.InApp, destination: "" }],
    });

    state.renotify = {
      intervalMinutes: 99999,
      steps: [{ after: 1, level: 50 }],
    };
    expect(renotifyIssue(state, undefined)).toBeNull();
    state.renotify = { intervalMinutes: 2.5, steps: [] };
    expect(renotifyIssue(state, undefined)).toBe(
      "The minutes between alerts must be a whole number."
    );
    state.renotify = { intervalMinutes: undefined, steps: [] };
    expect(renotifyIssue(state, undefined)).toBe(
      "The minutes between alerts must be a whole number."
    );
  });

  it("states a range only when both ends are served", () => {
    const state = parseRule(stored);
    state.renotify = { intervalMinutes: 2.5, steps: [] };

    for (const partial of [
      { maxRenotifyIntervalMinutes: limits.maxRenotifyIntervalMinutes },
      { minRenotifyIntervalMinutes: limits.minRenotifyIntervalMinutes },
    ]) {
      expect(renotifyIssue(state, partial)).toBe(
        "The minutes between alerts must be a whole number."
      );
    }
  });

  it("accepts a repeat with no steps listed", () => {
    const state = parseRule(stored);
    state.channels = [];
    state.renotify = { intervalMinutes: 10 };

    expect(renotifyIssue(state, limits)).toBeNull();
  });

  it("needs a channel for the first alert only when the rule has channels", () => {
    const inApp = {
      _uid: "a",
      channelType: ChannelType.InApp,
      destination: "",
    };
    const state = parseRule(stored);
    state.renotify = { intervalMinutes: 10, steps: [{ after: 2, level: 1 }] };
    const issueFor = (channels: ChannelDef[]) => {
      state.channels = channels;
      return renotifyIssue(state, limits);
    };

    expect(issueFor([])).toBeNull();
    expect(issueFor([{ ...inApp, fromLevel: 1 }])).not.toBeNull();
    expect(
      issueFor([
        { ...inApp, fromLevel: 1 },
        { ...inApp, fromLevel: 0 },
      ])
    ).toBeNull();
    expect(issueFor([{ ...inApp, fromLevel: 2 }])).toBeNull();
  });

  it("refuses a rule whose first alert goes to no channel", () => {
    expect(renotifyIssue(parseRule(stored), limits)).toBe(
      "The first alert goes to no channel. Set one channel to level 0."
    );
  });

  it("sends no clear for a new rule, which has nothing stored", () => {
    const body = buildCreateBody(parseRule(null));

    expect(body).not.toHaveProperty("clearRenotify");
    expect(body.renotify).toBeUndefined();
  });
});

describe("parseRule", () => {
  it("returns default state when passed null", () => {
    const state = parseRule(null);

    expect(state.name).toBe("");
    expect(state.description).toBe("");
    expect(state.isEnabled).toBe(true);
    // parseRule wraps non-composite roots in a single-child AND group so the
    // inline rule builder always edits at the group level.
    expect(state.condition?.type).toBe("composite");
    expect(state.condition?.composite?.operator).toBe("and");
    expect(state.condition?.composite?.conditions[0].type).toBe("threshold");
    expect(state.autoResolveEnabled).toBe(false);
    expect(state.autoResolveCondition).toBeNull();
  });

  it("wraps a leaf-rooted rule in a single-child AND group", () => {
    const state = parseRule({
      name: "Low Alert",
      description: "Alert when glucose is low",
      severity: AlertRuleSeverity.Warning,
      conditionType: AlertConditionType.Threshold,
      conditionParams: {
        operator: "<",
        value: 70,
      },
      isEnabled: true,
      sortOrder: 1,
    });

    expect(state.name).toBe("Low Alert");
    expect(state.condition?.type).toBe("composite");
    const inner = state.condition?.composite?.conditions[0];
    expect(inner?.type).toBe("threshold");
    expect(inner?.threshold?.operator).toBe("<");
    expect(inner?.threshold?.value).toBe(70);
  });

  it("leaves a composite-rooted rule untouched", () => {
    const state = parseRule({
      name: "Combo",
      conditionType: AlertConditionType.Composite,
      conditionParams: {
        operator: "or",
        conditions: [
          { type: "threshold", threshold: { operator: "<", value: 70 } },
          { type: "trend", trend: { bucket: "falling_fast" } },
        ],
      },
    });

    expect(state.condition?.type).toBe("composite");
    expect(state.condition?.composite?.operator).toBe("or");
    expect(state.condition?.composite?.conditions).toHaveLength(2);
  });

  it("fills snooze fields a stored rule omits with the backend's defaults", () => {
    const state = parseRule({
      name: "Low Alert",
      conditionType: "threshold",
      conditionParams: { operator: "<", value: 70 },
      clientConfiguration: { snooze: { smartSnooze: true } },
    } as never);

    expect(state.clientConfig.snooze.smartSnooze).toBe(true);
    expect(state.clientConfig.snooze.maxCount).toBe(3);
    expect(state.clientConfig.snooze.smartSnoozeExtendMinutes).toBe(10);
  });

  it("saves a rule without the sound and visual settings an earlier release stored on it", () => {
    const state = parseRule({
      name: "Low Alert",
      conditionType: "threshold",
      conditionParams: { operator: "<", value: 70 },
      clientConfiguration: {
        audio: { customSoundId: "custom-1" },
        visual: { flashEnabled: true },
        snooze: { maxCount: 5 },
      },
    } as never);

    const { clientConfiguration } = buildBody(state);
    expect(Object.keys(clientConfiguration).sort()).toEqual(["snooze"]);
    expect(clientConfiguration.snooze.maxCount).toBe(5);
  });

  it("stamps a distinct _uid on every node of a reloaded snooze group", () => {
    const state = parseRule({
      name: "Snooze",
      conditionType: AlertConditionType.Threshold,
      conditionParams: { operator: "<", value: 70 },
      clientConfiguration: {
        snooze: {
          conditions: [
            {
              type: "composite",
              composite: {
                operator: "and",
                conditions: [
                  {
                    type: "threshold",
                    threshold: { operator: "<", value: 70 },
                  },
                  { type: "trend", trend: { bucket: "falling" } },
                ],
              },
            },
          ],
        },
      },
    } as never);

    const nodes: ConditionNode[] = [];
    const walk = (node: ConditionNode) => {
      nodes.push(node);
      for (const child of node.composite?.conditions ?? []) walk(child);
      if (node.not?.child) walk(node.not.child);
      if (node.sustained?.child) walk(node.sustained.child);
    };
    for (const root of state.clientConfig.snooze.conditions) walk(root);

    expect(nodes).toHaveLength(3);
    expect(nodes.every((n) => typeof n._uid === "string" && n._uid.length > 0)).toBe(true);
    expect(new Set(nodes.map((n) => n._uid)).size).toBe(nodes.length);
  });

  it("parses auto-resolve params from a full ConditionNode envelope", () => {
    // The backend stores autoResolveParams as a self-describing envelope
    // (the wire shape includes the `type` discriminator alongside the
    // kind's payload field).
    const state = parseRule({
      name: "Test",
      conditionType: AlertConditionType.Threshold,
      conditionParams: { operator: "<", value: 70 },
      autoResolveEnabled: true,
      autoResolveParams: {
        type: "composite",
        composite: {
          operator: "and",
          conditions: [{ type: "threshold", threshold: { operator: ">", value: 80 } }],
        },
      },
    });

    expect(state.autoResolveEnabled).toBe(true);
    expect(state.autoResolveCondition?.type).toBe("composite");
  });

  it("wraps a leaf-rooted auto-resolve envelope in a single-child AND group", () => {
    const state = parseRule({
      name: "Test",
      conditionType: AlertConditionType.Threshold,
      conditionParams: { operator: "<", value: 70 },
      autoResolveEnabled: true,
      autoResolveParams: {
        type: "threshold",
        threshold: { operator: ">", value: 80 },
      },
    });

    expect(state.autoResolveCondition?.type).toBe("composite");
    expect(state.autoResolveCondition?.composite?.conditions[0].type).toBe("threshold");
  });

  it("parses the flat channel list and the allow-through-DND flag", () => {
    const state = parseRule({
      name: "Low Alert",
      conditionType: AlertConditionType.Threshold,
      conditionParams: { operator: "<", value: 70 },
      allowThroughDnd: true,
      channels: [
        {
          id: "11111111-1111-1111-1111-111111111111",
          channelType: ChannelType.DiscordDm,
          destination: "https://discord/webhook/x",
          destinationLabel: "Family channel",
          sortOrder: 1,
        },
        {
          id: "22222222-2222-2222-2222-222222222222",
          channelType: ChannelType.InApp,
          destination: "",
          destinationLabel: undefined,
          sortOrder: 0,
        },
      ],
    });

    expect(state.allowThroughDnd).toBe(true);
    expect(state.channels).toHaveLength(2);
    // Sorted by sortOrder, so InApp (0) comes before Discord (1).
    expect(state.channels[0].channelType).toBe("in_app");
    expect(state.channels[1].channelType).toBe("discord_dm");
    expect(state.channels[1].destinationLabel).toBe("Family channel");
  });

  it("opens a rule as it is stored: off, its closing conditions switched off, and no smart snooze", () => {
    const state = parseRule({
      name: "Test",
      conditionType: AlertConditionType.Threshold,
      conditionParams: { operator: "<", value: 70 },
      isEnabled: false,
      autoResolveEnabled: false,
      autoResolveParams: { type: "threshold", threshold: { operator: ">", value: 80 } },
      clientConfiguration: {},
    });

    expect(state.isEnabled).toBe(false);
    expect(state.autoResolveEnabled).toBe(false);
    expect(state.autoResolveCondition).not.toBeNull();
    expect(state.clientConfig.snooze.smartSnooze).toBe(false);
  });

  it("shows and saves no channel for a stored rule that has none", () => {
    const state = parseRule({
      name: "Test",
      conditionType: AlertConditionType.Threshold,
      conditionParams: { operator: "<", value: 70 },
    });

    expect(state.channels).toEqual([]);
    expect(buildBody(state).channels).toEqual([]);
    expect(state.allowThroughDnd).toBe(false);
  });

  it("starts a new rule with one in-app channel", () => {
    expect(parseRule(null).channels.map((c) => c.channelType)).toEqual(["in_app"]);
  });

  it("uses defaults for missing client configuration", () => {
    const state = parseRule({
      name: "Test",
      conditionType: AlertConditionType.Threshold,
      conditionParams: { operator: "<", value: 70 },
      clientConfiguration: undefined,
    });

    expect(state.clientConfig.snooze.defaultMinutes).toBe(15);
  });
});

describe("applyChannelDestination", () => {
  function webhookChannel(over: Partial<ChannelDef> = {}): ChannelDef {
    return {
      channelType: ChannelType.Webhook,
      destination: "https://receiver.example.com/hook",
      destinationLabel: "",
      ...over,
    };
  }

  const STORED = "https://receiver.example.com/hook";
  const ELSEWHERE = "https://elsewhere.example.com/hook";
  const storedWebhook = (over: AlertRuleChannelResponse = {}) =>
    toChannelDef({ channelType: ChannelType.Webhook, destination: STORED, ...over });

  it("keeps the saved secret for the stored address only, also when it is typed back", () => {
    const channel = storedWebhook({ hasSecret: true });
    applyChannelDestination(channel, STORED);
    expect(keepsStoredSecret(channel)).toBe(true);
    expect(toChannelRequest(channel).secret).toBeUndefined();

    applyChannelDestination(channel, ELSEWHERE);
    expect(keepsStoredSecret(channel)).toBe(false);
    expect(toChannelRequest(channel).secret).toBe("");

    applyChannelDestination(channel, STORED);
    expect(keepsStoredSecret(channel)).toBe(true);
    expect(toChannelRequest(channel).secret).toBeUndefined();
  });

  it("does not bring back a secret that was removed", () => {
    const channel = storedWebhook({ hasSecret: true });
    channel.hasSecret = false;
    applyChannelDestination(channel, ELSEWHERE);
    applyChannelDestination(channel, STORED);
    expect(toChannelRequest(channel).secret).toBe("");
  });

  it("sends a secret typed for the new address", () => {
    const channel = storedWebhook({ hasSecret: true });
    applyChannelDestination(channel, ELSEWHERE);
    channel.secret = "typed";
    expect(toChannelRequest(channel).secret).toBe("typed");
    channel.secret = "";
    expect(channelSecretToSave(channel)).toBe("");
  });

  it.each([true, false])(
    "has end and acknowledge messages as they were once the stored address is back: %s",
    (sendsFollowUps) => {
      const channel = storedWebhook({ sendsFollowUps });
      applyChannelDestination(channel, "https://elsewhere.example.com/hoo");
      applyChannelDestination(channel, ELSEWHERE);
      channel.sendsFollowUps = !sendsFollowUps;
      applyChannelDestination(channel, STORED);
      expect(channel.sendsFollowUps).toBe(sendsFollowUps);
    }
  );

  it("turns end and acknowledge messages off once a stored address is edited", () => {
    const channel = toChannelDef({
      channelType: ChannelType.Webhook,
      destination: "https://receiver.example.com/hook",
      sendsFollowUps: true,
    });
    applyChannelDestination(channel, channel.destination ?? "");
    expect(toChannelRequest(channel).sendsFollowUps).toBe(true);

    applyChannelDestination(channel, "https://elsewhere.example.com/hook");
    expect(toChannelRequest(channel).sendsFollowUps).toBe(false);
  });

  it("keeps end and acknowledge messages turned on for the address being typed", () => {
    const channel = webhookChannel({ destination: "", sendsFollowUps: true });
    applyChannelDestination(channel, "https://receiver.example.com/hook");
    expect(toChannelRequest(channel).sendsFollowUps).toBe(true);
  });
});

describe("toChannelRequest end and acknowledge messages", () => {
  it("sends them off for a webhook that nobody turned them on for", () => {
    const request = toChannelRequest({
      channelType: ChannelType.Webhook,
      destination: "https://a",
    });
    expect(request.sendsFollowUps).toBe(false);
  });

  it("says nothing of them for another channel type", () => {
    const request = toChannelRequest({
      channelType: ChannelType.InApp,
      destination: "",
      sendsFollowUps: true,
    });
    expect(request.sendsFollowUps).toBeUndefined();
  });
});

describe("a stored channel", () => {
  const STORED = "https://receiver.example.com/hook";
  const stopped = () =>
    toChannelDef({
      id: "channel-1",
      channelType: ChannelType.Webhook,
      destination: STORED,
      state: AlertChannelState.Stopped,
    });

  it("has its state only while its destination is the stored one", () => {
    const channel = stopped();
    expect(currentChannelState(channel).state).toBe(AlertChannelState.Stopped);

    applyChannelDestination(channel, "https://elsewhere.example.com/hook");
    expect(isStoredChannel(channel)).toBe(false);
    expect(currentChannelState(channel).state).toBeUndefined();

    applyChannelDestination(channel, STORED);
    expect(isStoredChannel(channel)).toBe(true);
    expect(currentChannelState(channel).state).toBe(AlertChannelState.Stopped);
  });

  it("keeps a destination that was not sent apart from an empty one", () => {
    const notSent = toChannelDef({ channelType: ChannelType.InApp, goesToCaller: true });
    expect(isDestinationWithheld(notSent)).toBe(true);
    expect(notSent.goesToCaller).toBe(true);
    expect(
      isDestinationWithheld(toChannelDef({ channelType: ChannelType.InApp, destination: "" }))
    ).toBe(false);
  });

  it("is one also when the API names no destination, and a new one is not", () => {
    expect(isStoredChannel(toChannelDef({ channelType: ChannelType.InApp }))).toBe(true);
    expect(isStoredChannel({ channelType: ChannelType.InApp, destination: "" })).toBe(false);
  });

  it("is sent without the stored destination", () => {
    const channel = stopped();
    applyChannelDestination(channel, "https://elsewhere.example.com/hook");
    expect(JSON.stringify(toChannelRequest(channel))).not.toContain(STORED);
  });
});

describe("buildBody webhook secret", () => {
  function webhookState(over: Partial<ChannelDef>) {
    const state = parseRule(null);
    state.channels = [
      {
        channelType: ChannelType.Webhook,
        destination: "https://receiver.example.com/hook",
        storedDestination: "https://receiver.example.com/hook",
        destinationLabel: "",
        ...over,
      },
    ];
    return state;
  }

  function sentSecret(over: Partial<ChannelDef>) {
    return buildBody(webhookState(over)).channels[0].secret;
  }

  it("omits the secret when the channel already has one, so the save keeps it", () => {
    expect(sentSecret({ hasSecret: true })).toBeUndefined();
  });

  it("sends an empty secret once the editor has removed the stored one", () => {
    expect(sentSecret({ hasSecret: false })).toBe("");
  });

  it("sends a typed secret over the stored one", () => {
    expect(sentSecret({ hasSecret: true, secret: "typed" })).toBe("typed");
  });
});

describe("buildBody", () => {
  it("produces no _uid fields in any part of the output", () => {
    const state = parseRule(null);
    const body = buildBody(state);
    const json = JSON.stringify(body);
    expect(json).not.toContain("_uid");
  });

  it("sends a group-rooted rule's conditions without _uid fields", () => {
    const state = parseRule(null);
    state.condition = defaultPayload("composite");
    state.condition.composite?.conditions.push(defaultPayload("iob"));
    expect(JSON.stringify(buildBody(state).conditionParams)).not.toContain("_uid");
  });

  it("two semantically-identical states with different _uids produce the same JSON", () => {
    // parseRule stamps fresh _uids on every call, so two invocations with the
    // same input will have different internal identities.
    const state1 = parseRule({
      name: "Low Alert",
      conditionType: AlertConditionType.Threshold,
      conditionParams: { operator: "<", value: 70 },
    });
    const state2 = parseRule({
      name: "Low Alert",
      conditionType: AlertConditionType.Threshold,
      conditionParams: { operator: "<", value: 70 },
    });
    expect(JSON.stringify(buildBody(state1))).toBe(JSON.stringify(buildBody(state2)));
  });

  it("flattens a single-child composite root to a leaf", () => {
    // parseRule always wraps leaf conditions in a single-child AND group;
    // buildBody must flatten it back before sending.
    const state = parseRule({
      name: "Test",
      conditionType: AlertConditionType.Threshold,
      conditionParams: { operator: ">", value: 180 },
    });
    const body = buildBody(state);
    expect(body.conditionType).toBe("threshold");
    expect(body.conditionParams).toEqual({ schema_version: 2, operator: ">", value: 180 });
  });

  it("converts empty description to undefined", () => {
    const state = parseRule(null); // description defaults to ""
    const body = buildBody(state);
    expect(body.description).toBeUndefined();
  });

  it("sets autoResolveParams to undefined when autoResolveCondition is null", () => {
    const state = parseRule(null);
    expect(state.autoResolveCondition).toBeNull();
    const body = buildBody(state);
    expect(body.autoResolveParams).toBeUndefined();
  });

  it("strips _uid from channels", () => {
    const state = parseRule({
      name: "Test",
      conditionType: AlertConditionType.Threshold,
      conditionParams: { operator: "<", value: 70 },
      channels: [{ channelType: ChannelType.InApp, destination: "", sortOrder: 0 }],
    });
    const body = buildBody(state);
    const json = JSON.stringify(body.channels);
    expect(json).not.toContain("_uid");
  });

  it("serialises a device_action channel as {channelType, destination, metadata}", () => {
    const state = parseRule({
      name: "Test",
      conditionType: AlertConditionType.Threshold,
      conditionParams: { operator: "<", value: 70 },
      channels: [
        {
          channelType: ChannelType.DeviceAction,
          destination: "companion",
          metadata: { capabilities: ["notify", "tray_flash"] },
          sortOrder: 0,
        },
      ],
    });
    const body = buildBody(state);
    const ch = body.channels[0];
    expect(ch.channelType).toBe("device_action");
    expect(ch.destination).toBe("companion");
    // Metadata is a JSON object (not a pre-stringified string) — the server
    // serialises it to JSONB.
    expect(ch.metadata).toEqual({ capabilities: ["notify", "tray_flash"] });
  });

  it("drops a nested group left with no conditions, and any wrapper around it", () => {
    const state = parseRule(null);
    state.condition = {
      type: "composite",
      composite: {
        operator: "and",
        conditions: [
          defaultPayload("threshold"),
          { type: "composite", composite: { operator: "or", conditions: [] } },
          {
            type: "not",
            not: { child: { type: "composite", composite: { operator: "and", conditions: [] } } },
          },
        ],
      },
    };
    const body = buildBody(state);
    expect(body.conditionType).toBe("threshold");
    expect(body.conditionParams).toEqual({ schema_version: 2, operator: "<", value: 70 });
  });

  it("keeps an empty root group so saving reports it", () => {
    const state = parseRule(null);
    state.condition = { type: "composite", composite: { operator: "and", conditions: [] } };
    const body = buildBody(state);
    expect(body.conditionType).toBe("composite");
    expect(body.conditionParams).toEqual({ schema_version: 2, operator: "and", conditions: [] });
  });

  it("drops empty groups from auto-resolve and snooze conditions", () => {
    const state = parseRule(null);
    const empty: ConditionNode = {
      type: "composite",
      composite: { operator: "or", conditions: [] },
    };
    state.autoResolveCondition = {
      type: "composite",
      composite: { operator: "and", conditions: [defaultPayload("iob"), empty] },
    };
    state.clientConfig.snooze.conditions = [empty, defaultPayload("trend")];
    const body = buildBody(state);
    expect(body.autoResolveParams).toEqual({
      schema_version: 2,
      type: "iob",
      iob: { operator: ">=", value: 1 },
    });
    expect(body.clientConfiguration.snooze.conditions).toEqual([
      { schema_version: 2, type: "trend", trend: { bucket: "falling" } },
    ]);
  });

  it("omits metadata for channels without it", () => {
    const state = parseRule({
      name: "Test",
      conditionType: AlertConditionType.Threshold,
      conditionParams: { operator: "<", value: 70 },
      channels: [{ channelType: ChannelType.InApp, destination: "", sortOrder: 0 }],
    });
    const body = buildBody(state);
    expect(body.channels[0].metadata).toBeUndefined();
  });
});

describe("parseChannelMetadata", () => {
  it("returns null for null/undefined", () => {
    expect(parseChannelMetadata(null)).toBeNull();
    expect(parseChannelMetadata(undefined)).toBeNull();
  });

  it("reads capabilities from a deserialised object", () => {
    expect(parseChannelMetadata({ capabilities: ["notify", "torch"] })).toEqual({
      capabilities: ["notify", "torch"],
    });
  });

  it("parses a JSON string form defensively", () => {
    expect(parseChannelMetadata('{"capabilities":["notify"]}')).toEqual({
      capabilities: ["notify"],
    });
  });

  it("returns null for malformed input", () => {
    expect(parseChannelMetadata("not json")).toBeNull();
    expect(parseChannelMetadata({ capabilities: "nope" })).toBeNull();
  });

  it("drops non-string capability entries", () => {
    expect(parseChannelMetadata({ capabilities: ["notify", 5, null, "torch"] })).toEqual({
      capabilities: ["notify", "torch"],
    });
  });

  it("round-trips a device_action channel through parseRule", () => {
    const state = parseRule({
      name: "Test",
      conditionType: AlertConditionType.Threshold,
      conditionParams: { operator: "<", value: 70 },
      channels: [
        {
          channelType: ChannelType.DeviceAction,
          destination: "companion",
          metadata: { capabilities: ["notify"] },
          sortOrder: 0,
        },
      ],
    });
    const device = state.channels.find((c) => c.channelType === "device_action");
    expect(device?.destination).toBe("companion");
    expect(device?.metadata).toEqual({ capabilities: ["notify"] });
  });
});

describe("validateChannels", () => {
  function channel(over: Partial<ChannelDef> = {}): ChannelDef {
    return {
      channelType: ChannelType.InApp,
      destination: "",
      destinationLabel: "",
      ...over,
    };
  }

  it("rejects a device_action channel with an empty destination", () => {
    const result = validateChannels([
      channel({ channelType: ChannelType.DeviceAction, destination: "" }),
    ]);
    expect(result).toMatch(/device kind/i);
  });

  it("accepts a device_action channel with a kind selected", () => {
    expect(
      validateChannels([
        channel({
          channelType: ChannelType.DeviceAction,
          destination: "companion",
          metadata: { capabilities: ["notify"] },
        }),
      ])
    ).toBeNull();
  });

  it("does not require a destination for non-device channels", () => {
    expect(
      validateChannels([
        channel({ channelType: ChannelType.InApp, destination: "" }),
        channel({ channelType: ChannelType.DiscordDm, destination: "" }),
      ])
    ).toBeNull();
  });

  it("accepts an empty channel list", () => {
    expect(validateChannels([])).toBeNull();
  });

  it("refuses to save a channel whose destination was not sent", () => {
    expect(validateChannels([toChannelDef({ channelType: ChannelType.InApp })])).toBe(
      "This page does not have the addresses of the channels. Load the page again, then make your change."
    );
  });
});

describe("browserTimeZone", () => {
  afterEach(() => vi.restoreAllMocks());

  const reporting = (timeZone: string) =>
    vi.spyOn(Intl.DateTimeFormat.prototype, "resolvedOptions").mockReturnValue({
      ...new Intl.DateTimeFormat().resolvedOptions(),
      timeZone,
    });

  it("is the zone the browser reports", () => {
    reporting("Europe/London");
    expect(browserTimeZone()).toBe("Europe/London");
  });

  it("is undefined when the browser cannot tell, so the rule uses the tenant's zone", () => {
    reporting("Etc/Unknown");
    expect(browserTimeZone()).toBeUndefined();
    expect(defaultPayload("time_of_day").time_of_day?.timezone).toBeUndefined();
  });

  it("is undefined for an id Intl rejects", () => {
    reporting("Not/AZone");
    expect(browserTimeZone()).toBeUndefined();
  });
});

describe("reading a stored rule", () => {
  const stored = (overrides: Partial<AlertRuleResponse>): AlertRuleResponse => ({
    name: "Stored",
    conditionType: AlertConditionType.Threshold,
    conditionParams: { operator: "<", value: 70 },
    ...overrides,
  });

  it("writes the values the editor shows for fields the rule leaves out", () => {
    const state = parseRule(
      stored({
        conditionType: AlertConditionType.Composite,
        conditionParams: {
          operator: "and",
          conditions: [
            { type: "iob", iob: { value: 2 } },
            { type: "not", not: { child: { type: "threshold", threshold: { value: 70 } } } },
            { type: "time_of_day", time_of_day: { timezone: "Europe/London" } },
          ],
        },
      })
    );

    expect(buildBody(state).conditionParams).toEqual({
      schema_version: 2,
      operator: "and",
      conditions: [
        { type: "iob", iob: { operator: ">=", value: 2 } },
        {
          type: "not",
          not: { child: { type: "threshold", threshold: { operator: "<", value: 70 } } },
        },
        {
          type: "time_of_day",
          time_of_day: { from: "00:00", to: "23:59", timezone: "Europe/London" },
        },
      ],
    });
  });

  it("fills auto-resolve and snooze leaves too", () => {
    const state = parseRule(
      stored({
        autoResolveEnabled: true,
        autoResolveParams: { type: "staleness", staleness: { minutes: 20 } },
        clientConfiguration: {
          snooze: {
            smartSnooze: true,
            conditions: [{ type: "pump_suspended", pump_suspended: {} }],
          },
        },
      })
    );
    const body = buildBody(state);

    expect(body.autoResolveParams).toEqual({
      schema_version: 2,
      type: "staleness",
      staleness: { operator: ">=", minutes: 20 },
    });
    expect(body.clientConfiguration.snooze.conditions).toEqual([
      { schema_version: 2, type: "pump_suspended", pump_suspended: { is_active: false } },
    ]);
  });

  it("saves a group with no list or child without throwing, keeping a root one for the save to report", () => {
    const state = parseRule(
      stored({
        conditionType: AlertConditionType.Composite,
        conditionParams: {
          operator: "and",
          conditions: [
            { type: "threshold", threshold: { operator: "<", value: 70 } },
            { type: "composite", composite: { operator: "or" } },
            { type: "not", not: {} },
            null,
          ],
        },
        autoResolveEnabled: true,
        autoResolveParams: { type: "composite", composite: { operator: "and" } },
      })
    );
    const body = buildBody(state);

    expect(body.conditionParams).toEqual({ schema_version: 2, operator: "<", value: 70 });
    expect(body.autoResolveParams).toEqual({
      schema_version: 2,
      type: "composite",
      composite: { operator: "and" },
    });
  });
});

describe("the condition schema", () => {
  const markers = (value: unknown): number =>
    JSON.stringify(value).split('"schema_version"').length - 1;

  it("names schema 2 at the root of the body, the auto-resolve tree and each snooze condition, and nowhere below", () => {
    const state = parseRule(null);
    state.condition = {
      type: "composite",
      composite: {
        operator: "or",
        conditions: [defaultPayload("threshold"), defaultPayload("rate_of_change")],
      },
    };
    state.autoResolveCondition = {
      type: "composite",
      composite: {
        operator: "and",
        conditions: [defaultPayload("iob"), defaultPayload("staleness")],
      },
    };
    state.clientConfig.snooze.conditions = [defaultPayload("trend"), defaultPayload("composite")];
    const body = buildBody(state);

    expect(body.conditionParams).toMatchObject({
      schema_version: CONDITION_SCHEMA_VERSION,
      operator: "or",
    });
    expect(markers(body.conditionParams)).toBe(1);
    expect(body.autoResolveParams).toMatchObject({ schema_version: 2, type: "composite" });
    expect(markers(body.autoResolveParams)).toBe(1);
    expect(body.clientConfiguration.snooze.conditions).toHaveLength(2);
    for (const condition of body.clientConfiguration.snooze.conditions) {
      expect(condition).toMatchObject({ schema_version: 2 });
      expect(markers(condition)).toBe(1);
    }
  });

  it("drops a stored root's schema on load, so the editor neither shows nor doubles it", () => {
    const state = parseRule({
      name: "Stored",
      conditionType: AlertConditionType.Threshold,
      conditionParams: { schema_version: 2, operator: "<", value: 70 },
      autoResolveEnabled: true,
      autoResolveParams: {
        schema_version: 2,
        type: "threshold",
        threshold: { operator: ">", value: 80 },
      },
      clientConfiguration: {
        snooze: { conditions: [{ schema_version: 2, type: "trend", trend: { bucket: "rising" } }] },
      } as never,
    });

    expect(state.condition?.composite?.conditions[0].threshold).toEqual({
      operator: "<",
      value: 70,
    });
    expect(markers(state.condition)).toBe(0);
    expect(markers(state.autoResolveCondition)).toBe(0);
    expect(markers(state.clientConfig.snooze.conditions)).toBe(0);

    const body = buildBody(state);
    expect(body.conditionParams).toEqual({ schema_version: 2, operator: "<", value: 70 });
    expect(body.autoResolveParams).toEqual({
      schema_version: 2,
      type: "threshold",
      threshold: { operator: ">", value: 80 },
    });
    expect(body.clientConfiguration.snooze.conditions).toEqual([
      { schema_version: 2, type: "trend", trend: { bucket: "rising" } },
    ]);
  });

  it("names the schema in the trees a replay judges", () => {
    const state = parseRule(null);
    state.autoResolveCondition = defaultPayload("threshold");
    const replay = toReplayRule(state, "id", undefined);

    expect(JSON.parse(replay.conditionParams ?? "null")).toEqual({
      schema_version: 2,
      operator: "<",
      value: 70,
    });
    expect(JSON.parse(replay.autoResolveParams ?? "null")).toMatchObject({
      schema_version: 2,
      type: "threshold",
    });
  });

  it("shows a stored schema 2 leaf's missing operands as the editor reads them", () => {
    expect(nodeFromApi("rate_of_change", { schema_version: 2, value: -2 })?.rate_of_change).toEqual(
      {
        operator: "<=",
        value: -2,
      }
    );
    expect(nodeFromApi("threshold", { value: 70 })?.threshold).toEqual({
      operator: "<",
      value: 70,
    });
    for (const kind of ["staleness", "site_age", "sensor_age"] as const) {
      expect(nodeFromApi(kind, {})?.[kind], kind).toEqual({ operator: ">=", minutes: 0 });
    }
  });
});

describe("the missing-data settings in a save", () => {
  it("leaves both out of a rule read without them, so an update keeps the stored values", () => {
    const body = buildBody(parseRule({ name: "Low", conditionType: AlertConditionType.Threshold }));

    expect(body.onUnknown).toBeUndefined();
    expect(body.glucoseFreshnessMinutes).toBeUndefined();
    expect(body.clearGlucoseFreshness).toBeUndefined();
  });

  it("sends the stored choice and bound back unchanged", () => {
    const body = buildBody(
      parseRule({
        name: "Low",
        conditionType: AlertConditionType.Threshold,
        onUnknown: "not_met",
        glucoseFreshnessMinutes: 20,
      })
    );

    expect(body).toMatchObject({ onUnknown: "not_met", glucoseFreshnessMinutes: 20 });
  });

  it("asks for the default bound only when told to, and a create never does", () => {
    const state = parseRule({
      name: "Low",
      conditionType: AlertConditionType.Threshold,
      glucoseFreshnessMinutes: 20,
    });
    state.glucoseFreshnessMinutes = undefined;
    state.clearGlucoseFreshness = true;

    expect(buildBody(state).clearGlucoseFreshness).toBe(true);
    expect(buildCreateBody(state)).not.toHaveProperty("clearGlucoseFreshness");
  });

  it("replays the stored choice and bound, and sends the default for a cleared bound", () => {
    const state = parseRule({
      name: "Low",
      conditionType: AlertConditionType.Threshold,
      onUnknown: "met",
      glucoseFreshnessMinutes: 20,
    });

    expect(toReplayRule(state, "id", 11)).toMatchObject({
      id: "id",
      onUnknown: "met",
      glucoseFreshnessMinutes: 20,
    });

    state.glucoseFreshnessMinutes = undefined;
    state.clearGlucoseFreshness = true;
    expect(toReplayRule(state, "id", 11).glucoseFreshnessMinutes).toBe(11);
  });

  it.each([true, false])("tells a replay whether the rule passes Do Not Disturb: %s", (passes) => {
    const state = parseRule({ name: "Low", allowThroughDnd: passes });

    expect(toReplayRule(state, "id", undefined).allowThroughDnd).toBe(passes);
  });

  it("knows whether the rule loaded with a bound of its own", () => {
    expect(parseRule({ name: "Low", glucoseFreshnessMinutes: 20 }).hasStoredFreshnessBound).toBe(
      true
    );
    expect(parseRule({ name: "Low" }).hasStoredFreshnessBound).toBe(false);
  });

  it("refuses a bound outside the range the API gave", () => {
    const options = tight;
    const min = options.minGlucoseFreshnessMinutes!;
    const max = options.maxGlucoseFreshnessMinutes!;
    const state = parseRule(null);

    state.glucoseFreshnessMinutes = max;
    expect(freshnessIssue(state, options)).toBeNull();
    state.glucoseFreshnessMinutes = max + 1;
    expect(freshnessIssue(state, options)).toBe(`Enter a whole number from ${min} to ${max}.`);
    state.glucoseFreshnessMinutes = min;
    expect(freshnessIssue(state, options)).toBeNull();
    state.glucoseFreshnessMinutes = min - 1;
    expect(freshnessIssue(state, options)).not.toBeNull();
    state.glucoseFreshnessMinutes = 2.5;
    expect(freshnessIssue(state, options)).not.toBeNull();
    state.glucoseFreshnessMinutes = undefined;
    expect(freshnessIssue(state, options)).toBeNull();
  });

  it("asks for a whole number of minutes when the API gave no range", () => {
    const state = parseRule(null);
    state.glucoseFreshnessMinutes = 2.5;
    expect(freshnessIssue(state, undefined)).toBe("Enter a whole number of minutes.");
  });
});

describe("curve choice", () => {
  const plain = (): PredictedCondition => ({ operator: "<", value: 70, within_minutes: 30 });

  it("reads no choice when the condition names no curve", () => {
    expect(curveChoice(plain())).toBeUndefined();
  });

  it("keeps one choice at a time, so a save never sends two", () => {
    const p = plain();
    setCurveChoice(p, "curve");
    expect(p).toMatchObject({ curve: ForecastCurve.Iob, min_of: undefined, max_of: undefined });
    setCurveChoice(p, "min_of");
    expect(p.curve).toBeUndefined();
    expect(p.min_of).toEqual([
      ForecastCurve.Iob,
      ForecastCurve.Cob,
      ForecastCurve.Uam,
      ForecastCurve.Zt,
    ]);
    p.min_of = [ForecastCurve.Uam];
    setCurveChoice(p, "max_of");
    expect(p).toMatchObject({ curve: undefined, min_of: undefined, max_of: [ForecastCurve.Uam] });
    expect(curveChoice(p)).toBe("max_of");
  });

  it("never stores the default as a choice", () => {
    const stored = nodeFromApi("predicted", {
      operator: "<",
      value: 70,
      within_minutes: 30,
      curve: ForecastCurve.Default,
    });
    expect(stored?.predicted?.curve).toBeUndefined();
    expect(curveChoice({ ...plain(), curve: ForecastCurve.Default })).toBeUndefined();

    const p = plain();
    p.max_of = [ForecastCurve.Default, ForecastCurve.Zt];
    setCurveChoice(p, "curve");
    expect(p.curve).toBe(ForecastCurve.Zt);
  });

  it("clears every choice, back to the default forecast", () => {
    const p = plain();
    setCurveChoice(p, "min_of");
    clearCurveChoice(p);
    expect(curveChoice(p)).toBeUndefined();
    const sent: unknown = JSON.parse(
      JSON.stringify(nodeToApi({ type: "predicted", predicted: p })?.conditionParams)
    );
    expect(sent).toEqual({ operator: "<", value: 70, within_minutes: 30 });
  });
});

describe("loop conditions", () => {
  it("start with a comparison the engine reads, and take a clear margin", () => {
    for (const kind of ["eventual_glucose", "carbs_required"] as const) {
      const node = defaultPayload(kind);
      expect(node.type).toBe(kind);
      expect(node[kind]).toMatchObject({ operator: expect.any(String), value: expect.any(Number) });
    }
  });
});

describe("conditions on a time window", () => {
  it("start with a window and a comparison the engine reads", () => {
    expect(defaultPayload("glucose_change").glucose_change).toEqual({
      operator: "<=",
      value: -30,
      window_minutes: 15,
    });
    expect(defaultPayload("glucose_extreme").glucose_extreme).toEqual({
      of: AlertWindowExtreme.Min,
      operator: "<",
      value: 70,
      window_minutes: 60,
    });
    expect(defaultPayload("glucose_count").glucose_count).toEqual({
      reading: { operator: "<", value: 70 },
      window_minutes: 60,
      count: { operator: ">=", value: 3 },
    });
  });

  it("offer a clear margin on a change and an extreme, never on a count", () => {
    for (const kind of ["glucose_change", "glucose_extreme"] as const) {
      expect(marginedPayload(defaultPayload(kind), "notify", false), kind).toBeDefined();
    }
    expect(marginedPayload(defaultPayload("glucose_count"), "notify", false)).toBeUndefined();
  });

  it("fill what a stored rule leaves out, so a save sends what the editor shows", () => {
    expect(nodeFromApi("glucose_change", { operator: "<" })?.glucose_change).toEqual({
      operator: "<",
      value: 0,
      window_minutes: 15,
    });
    expect(nodeFromApi("glucose_count", { percent: { value: 20 } })?.glucose_count).toEqual({
      reading: { operator: ">=", value: 0 },
      window_minutes: 15,
      percent: { operator: ">=", value: 20 },
    });
    const neither = nodeFromApi("glucose_count", {
      reading: { operator: "<", value: 70 },
      window_minutes: 30,
      count: null,
    });
    expect(JSON.parse(JSON.stringify(nodeToApi(neither)?.conditionParams))).toEqual({
      reading: { operator: "<", value: 70 },
      window_minutes: 30,
      count: { operator: ">=", value: 0 },
    });
  });

  it("keep one tally at a time, so a save never sends both", () => {
    const p: GlucoseCountCondition = {
      reading: { operator: "<", value: 70 },
      window_minutes: 60,
      count: { operator: ">", value: 2.6 },
    };
    expect(windowTally(p)).toBe("count");

    setWindowTally(p, "percent");
    expect(p).toMatchObject({ count: undefined, percent: { operator: ">", value: 2.6 } });
    expect(windowTally(p)).toBe("percent");

    p.percent = { operator: ">=", value: 250 };
    setWindowTally(p, "count");
    expect(p).toMatchObject({ percent: undefined, count: { operator: ">=", value: 250 } });

    setWindowTally(p, "percent");
    expect(p.percent?.value).toBe(100);
  });

  it("round a count to a whole number of readings", () => {
    const p: GlucoseCountCondition = {
      window_minutes: 60,
      percent: { operator: ">=", value: 12.5 },
    };
    setWindowTally(p, "count");
    expect(p.count).toEqual({ operator: ">=", value: 13 });
  });
});

describe("markChannelsSaved", () => {
  const SITE = "https://receiver.example.com/hook";
  const stopped: AlertRuleChannelResponse = {
    id: "stored-1",
    channelType: ChannelType.Webhook,
    destination: SITE,
    state: AlertChannelState.Stopped,
    typedIn: true,
    hasSecret: true,
    sendsFollowUps: true,
    fromLevel: 1,
    destinationLabel: "Trimmed",
  };
  const withChannels = (...channels: ChannelDef[]) => ({ ...parseRule(null), channels });
  const added = (over: Partial<ChannelDef> = {}): ChannelDef => ({
    _uid: "row-1",
    channelType: ChannelType.Webhook,
    destination: SITE,
    destinationLabel: "Typed",
    secret: "typed",
    ...over,
  });

  it("gives an unedited row all that the server stored, and keeps its place on the page", () => {
    const state = withChannels(added());
    markChannelsSaved(state, structuredClone(state), [stopped]);
    expect(state.channels[0]).toEqual({
      ...toChannelDef(stopped),
      _uid: "row-1",
      secret: undefined,
    });
    expect(toChannelRequest(state.channels[0]).secret).toBeUndefined();
  });

  it("matches the rows by their order in the save, whatever was removed or added since", () => {
    const sent = withChannels(added(), added({ _uid: "row-2", destination: "https://b.example" }));
    const state = withChannels(added({ _uid: "row-3" }), structuredClone(sent.channels[1]));
    markChannelsSaved(state, sent, [
      stopped,
      { ...stopped, id: "stored-2", destination: "https://b.example" },
    ]);
    expect(state.channels.map((c) => c.id)).toEqual([undefined, "stored-2"]);
  });

  it("moves the state with the address when two rows swapped theirs", () => {
    const active = {
      ...stopped,
      id: "stored-2",
      destination: "https://b.example",
      state: AlertChannelState.Active,
    };
    const state = withChannels(toChannelDef(stopped), toChannelDef(active));
    applyChannelDestination(state.channels[0], active.destination);
    applyChannelDestination(state.channels[1], SITE);
    markChannelsSaved(state, structuredClone(state), [active, stopped]);
    expect(state.channels.map((c) => [c.id, currentChannelState(c).state])).toEqual([
      ["stored-2", AlertChannelState.Active],
      ["stored-1", AlertChannelState.Stopped],
    ]);
  });

  it("keeps what was edited while the save ran", () => {
    const sent = withChannels(added());
    const edits: Partial<ChannelDef> = {
      destinationLabel: "Later",
      secret: "later",
      sendsFollowUps: false,
      fromLevel: 2,
      metadata: { capabilities: ["notify"] },
    };
    const state = withChannels(added(edits));
    sent.channels[0].sendsFollowUps = true;
    markChannelsSaved(state, sent, [stopped]);
    expect(state.channels[0]).toMatchObject({ ...edits, id: "stored-1" });
  });

  it.each<[string, Partial<ChannelDef>]>([
    ["a new one", {}],
    ["one for a new address", { hasSecret: true, storedDestination: "https://a.example" }],
  ])("removes the stored secret when %s is cleared while the save ran", (_, was) => {
    const sent = withChannels(added(was));
    const state = withChannels(added({ ...was, secret: "" }));
    markChannelsSaved(state, sent, [stopped]);
    expect(toChannelRequest(state.channels[0]).secret).toBe("");
  });

  it("keeps the replacement of a stored secret, which can no longer be brought back", () => {
    const was = { hasSecret: true, storedDestination: SITE };
    const state = withChannels(added({ ...was, secret: "" }));
    markChannelsSaved(state, withChannels(added(was)), [stopped]);
    expect(keepsStoredSecret(state.channels[0])).toBe(true);
  });

  it("keeps a secret that another save stored in between", () => {
    const state = withChannels(added({ secret: undefined }));
    markChannelsSaved(state, structuredClone(state), [stopped]);
    expect(toChannelRequest(state.channels[0]).secret).toBeUndefined();
  });

  it("does not bring back a secret that was removed while the save ran", () => {
    const sent = withChannels(added({ secret: undefined, hasSecret: true }));
    const state = withChannels(added({ secret: "", hasSecret: false }));
    markChannelsSaved(state, sent, [stopped]);
    expect(toChannelRequest(state.channels[0]).secret).toBe("");
  });

  it("keeps an address typed while the save ran, with its secret and without the stored state", () => {
    const sent = withChannels(added());
    const state = structuredClone(sent);
    applyChannelDestination(state.channels[0], "https://later.example");
    markChannelsSaved(state, sent, [stopped]);
    const [row] = state.channels;
    expect(row.destination).toBe("https://later.example");
    expect(currentChannelState(row).state).toBeUndefined();
    expect(toChannelRequest(row)).toMatchObject({ secret: "typed", sendsFollowUps: false });

    applyChannelDestination(row, SITE);
    expect(currentChannelState(row).state).toBe(AlertChannelState.Stopped);
    expect(row.sendsFollowUps).toBe(true);
  });

  it.each([
    ["no channels", undefined],
    ["another number of channels", []],
    ["another type of channel", [{ ...stopped, channelType: ChannelType.ResendEmail }]],
  ])("changes nothing when the answer has %s", (_, answer) => {
    const state = withChannels(added());
    markChannelsSaved(state, structuredClone(state), answer);
    expect(state.channels[0]).toEqual(added());
  });
});

describe("markSaved", () => {
  const withBound = (minutes: number | undefined) => ({
    ...parseRule(null),
    glucoseFreshnessMinutes: minutes,
  });

  it("knows a bound was stored, so that emptying it later clears it", () => {
    const state = withBound(20);
    markSaved(state, state);
    expect(state).toMatchObject({ hasStoredFreshnessBound: true, clearGlucoseFreshness: false });
  });

  it("clears a bound that was emptied while the save that stored it ran", () => {
    const state = withBound(undefined);
    markSaved(state, withBound(20));
    expect(buildBody(state).clearGlucoseFreshness).toBe(true);
  });

  it("has nothing left to clear once a clearing save is stored", () => {
    const state = {
      ...withBound(undefined),
      hasStoredFreshnessBound: true,
      clearGlucoseFreshness: true,
    };
    markSaved(state, state);
    expect(buildBody(state).clearGlucoseFreshness).toBeUndefined();
  });

  it("stops a repeat that was turned off while the save that stored it ran", () => {
    const state = { ...parseRule(null), renotify: null };
    markSaved(state, { ...state, renotify: { intervalMinutes: 10, steps: [] } });
    expect(buildBody(state).clearRenotify).toBe(true);
    markSaved(state, state);
    expect(buildBody(state).clearRenotify).toBeUndefined();
  });
});
