import { flushSync } from "svelte";
import { render } from "vitest-browser-svelte";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { page as pageState } from "$app/state";
import {
  AlarmUrgency,
  AlertRuleSeverity,
  type ActiveExcursionResponse,
  type EffectiveAlarm,
} from "@nocturne/api-client";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import type { FakeTrackedAlarm, fakeTrackedAlarms } from "#lib/test-stubs/tracked-alarms.js";

let activeAlerts = $state<ActiveExcursionResponse[]>([]);
const calls = vi.hoisted(() => ({
  sounds: [] as (string | null)[],
  options: [] as { urgency: unknown; untilStopped?: boolean }[],
  vibrations: 0,
  stops: 0,
  dropped: false,
  reads: [] as unknown[],
  read: (): Promise<EffectiveAlarm | undefined> => Promise.resolve(undefined),
  /** Ends the sound that plays. */
  end: () => {},
}));
const channel = vi.hoisted(() => ({}) as { tracked: ReturnType<typeof fakeTrackedAlarms> });

vi.mock("#lib/api/generated/alerts.generated.remote.js", () => ({
  getActiveAlerts: () => remoteQuery(() => activeAlerts),
}));
vi.mock("#lib/api/generated/uiSettings.generated.remote.js", () => ({
  getEffectiveAlarm: (args: unknown) => {
    let current: EffectiveAlarm | undefined;
    return remoteQuery(() => current, {
      refresh: async () => {
        calls.reads.push(args);
        current = await calls.read();
      },
    });
  },
}));
vi.mock("#lib/audio/alarm-sounds.js", async () => {
  const { fakeTrackedAlarms } = await import("#lib/test-stubs/tracked-alarms.js");
  const playback = () => {
    const stop = () => {
      calls.stops++;
    };
    return {
      done: new Promise<void>((resolve) => (calls.end = resolve)),
      stop,
      stopUpTo: stop,
    };
  };
  channel.tracked = fakeTrackedAlarms(
    (id, options) => {
      if (calls.dropped) return null;
      calls.sounds.push(id);
      calls.options.push(options);
      return playback();
    },
    () => {
      calls.vibrations++;
      return playback();
    }
  );
  return {
    trackAlarm: channel.tracked.trackAlarm,
    isOutrankedByAlarm: channel.tracked.isOutrankedByAlarm,
  };
});

import AlertSurfaces from "./AlertSurfaces.svelte";
import Harness from "./WarningAlertSoundHarness.test.svelte";

const answer = (overrides: Partial<EffectiveAlarm> = {}): EffectiveAlarm => ({
  profile: { id: "low", name: "Low", audio: { soundId: "bell" } },
  fire: true,
  playSound: true,
  soundId: "bell",
  vibrate: true,
  maxVolume: 40,
  startVolume: 10,
  emergencyContacts: [],
  ...overrides,
});

let next = 0;
/** An alert of its own: the tab remembers the ones it sounded, across tests too. */
function warning(overrides: Partial<ActiveExcursionResponse> = {}): ActiveExcursionResponse {
  return {
    id: `w${++next}`,
    ruleName: "High",
    severity: AlertRuleSeverity.Warning,
    startedAt: new Date().toISOString(),
    ...overrides,
  };
}

async function show(alerts: ActiveExcursionResponse[]) {
  activeAlerts = alerts;
  flushSync();
  await settled();
}

const settled = () => new Promise((resolve) => setTimeout(resolve, 5));

/** The alarm the last harness tracks. */
const alarm = (): FakeTrackedAlarm => channel.tracked.alarms.at(-1)!;

async function mount(alerts: ActiveExcursionResponse[] = []) {
  activeAlerts = alerts;
  const view = await render(Harness);
  await settled();
  return view;
}

describe("soundWarningAlerts", () => {
  beforeEach(() => {
    pageState.data = { hasAccount: true, effectivePermissions: ["alerts.read"] };
    calls.sounds = [];
    calls.options = [];
    calls.vibrations = 0;
    calls.stops = 0;
    calls.dropped = false;
    calls.reads = [];
    calls.read = () => Promise.resolve(answer());
  });

  // First in the file: the page keeps the last answer.
  it("plays the default sound when the read fails and none was answered before", async () => {
    vi.spyOn(console, "error").mockImplementation(() => {});
    calls.read = () => Promise.reject(new Error("offline"));
    await mount([warning()]);

    expect(calls.sounds).toEqual([null]);
    expect(calls.options).toMatchObject([{ urgency: AlarmUrgency.Warning, volume: 100 }]);
  });

  it("plays the warning profile's sound, and not until it is stopped", async () => {
    await mount([warning()]);

    expect(calls.reads).toEqual([{ urgency: AlarmUrgency.Warning, ruleAlert: true }]);
    expect(calls.sounds).toEqual(["bell"]);
    expect(calls.options).toMatchObject([{ urgency: AlarmUrgency.Warning, volume: 40 }]);
    expect(calls.options[0].untilStopped).toBe(false);
  });

  it("sounds a warning wherever the alert surfaces are mounted, and leaves a critical alert to the takeover", async () => {
    activeAlerts = [warning()];
    const view = await render(AlertSurfaces);
    await settled();
    expect(calls.reads).toEqual([{ urgency: AlarmUrgency.Warning, ruleAlert: true }]);
    expect(calls.sounds).toEqual(["bell"]);
    await view.unmount();

    calls.reads = [];
    activeAlerts = [warning({ severity: AlertRuleSeverity.Critical })];
    await render(AlertSurfaces);
    await settled();
    expect(calls.reads).toEqual([{ urgency: AlarmUrgency.Urgent, ruleAlert: true }]);
  });

  it("plays it once for each alert: not on a poll, after a snooze, or when the page mounts again", async () => {
    const alert = warning();
    const view = await mount([alert]);
    calls.end();
    await show([{ ...alert }]);
    await show([{ ...alert, snoozedUntil: new Date(Date.now() + 600_000).toISOString() }]);
    await show([{ ...alert }]);
    await view.unmount();
    await mount([{ ...alert }]);

    expect(calls.sounds).toEqual(["bell"]);
    expect(JSON.parse(sessionStorage.getItem("nocturne:alerts-sounded") ?? "[]")).toContain(
      alert.id
    );
  });

  it("plays again for a new alert beside one that already sounded", async () => {
    const first = warning();
    await mount([first]);
    await show([first, warning()]);

    expect(calls.sounds).toEqual(["bell", "bell"]);
  });

  it("plays one sound for alerts that arrive together", async () => {
    await mount([warning(), warning()]);

    expect(calls.sounds).toEqual(["bell"]);
  });

  it.each([
    ["critical", { severity: AlertRuleSeverity.Critical }],
    ["info", { severity: AlertRuleSeverity.Info }],
    ["acknowledged", { acknowledgedAt: "2026-10-04T00:00:00Z" }],
    ["muted", { mutedByCaller: true }],
    ["snoozed", { snoozedUntil: "2026-10-04T00:00:00Z" }],
    ["silent", { silencedAt: "2026-10-04T00:00:00Z" }],
  ])("plays nothing for an alert that is %s", async (_name, overrides) => {
    await mount([warning(overrides)]);

    expect(calls.reads).toEqual([]);
    expect(calls.sounds).toEqual([]);
  });

  it("plays nothing for a viewer without an account", async () => {
    pageState.data = { hasAccount: false, effectivePermissions: ["alerts.read"] };
    await mount([warning()]);

    expect(calls.reads).toEqual([]);
    expect(calls.sounds).toEqual([]);
  });

  it.each([
    ["the in-app alarm is off", { fire: false }],
    ["the sound and vibration are off", { playSound: false, vibrate: false }],
  ])("plays nothing, and does not read again on a poll, when %s", async (_name, overrides) => {
    calls.read = () => Promise.resolve(answer(overrides));
    const alert = warning();
    await mount([alert]);
    await show([{ ...alert }]);

    expect(calls.reads).toHaveLength(1);
    expect(calls.sounds).toEqual([]);
    expect(calls.vibrations).toBe(0);
    expect(alarm().up).toBe(false);
  });

  it("does as the last answer said when a read fails", async () => {
    vi.spyOn(console, "error").mockImplementation(() => {});
    const first = warning();
    await mount([first]);
    calls.read = () => Promise.reject(new Error("offline"));
    const second = warning();
    await show([first, second]);
    expect(calls.sounds).toEqual(["bell", "bell"]);

    calls.read = () => Promise.resolve(answer({ playSound: false, vibrate: false }));
    const third = warning();
    await show([first, second, third]);
    calls.read = () => Promise.reject(new Error("offline"));
    await show([first, second, third, warning()]);
    expect(calls.sounds).toEqual(["bell", "bell"]);
  });

  it("takes its alarm down when the sound ends, so nothing plays it again", async () => {
    await mount([warning()]);
    expect(alarm().up).toBe(true);

    calls.end();
    await settled();

    expect(alarm().up).toBe(false);
  });

  it("stops the sound when its alert is acknowledged", async () => {
    const alert = warning();
    await mount([alert]);
    await show([{ ...alert, acknowledgedAt: new Date().toISOString() }]);

    expect(calls.stops).toBe(1);
    expect(alarm().up).toBe(false);
  });

  it("stops the sound when the page goes", async () => {
    const view = await mount([warning()]);
    await view.unmount();

    expect(calls.stops).toBe(1);
  });

  it("plays nothing for an alert that went while its profile was read", async () => {
    let serve = (_: EffectiveAlarm) => {};
    calls.read = () => new Promise((resolve) => (serve = resolve));
    await mount([warning()]);
    await show([]);
    serve(answer());
    await settled();

    expect(calls.sounds).toEqual([]);
  });

  describe("under a critical alert", () => {
    it("waits, then plays when the critical alert goes", async () => {
      const critical = channel.tracked.trackAlarm();
      critical.show(AlarmUrgency.Urgent);
      await mount([warning()]);
      const waiting = channel.tracked.alarms.at(-1)!;
      expect(calls.sounds).toEqual([]);
      expect(waiting.waiting).toBe(true);

      critical.lower();
      waiting.comeBack();
      await settled();

      expect(calls.sounds).toEqual(["bell"]);
    });

    it("waits when the critical alert comes while the profile is read", async () => {
      const critical = channel.tracked.trackAlarm();
      calls.read = () => {
        critical.show(AlarmUrgency.Urgent);
        return Promise.resolve(answer());
      };
      await mount([warning()]);

      expect(calls.sounds).toEqual([]);
      expect(alarm().waiting).toBe(true);
      critical.lower();
    });

    it("stays unheard when the channel drops its sound, and plays when it comes back", async () => {
      calls.dropped = true;
      await mount([warning()]);
      expect(alarm().waiting).toBe(true);

      calls.dropped = false;
      alarm().comeBack();
      await settled();

      expect(calls.sounds).toEqual(["bell"]);
    });

    it("is dropped when its alert goes first", async () => {
      const critical = channel.tracked.trackAlarm();
      critical.show(AlarmUrgency.Urgent);
      await mount([warning()]);
      await show([]);

      expect(alarm().up).toBe(false);
      expect(calls.sounds).toEqual([]);
      critical.lower();
    });
  });
});
