import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { describe, it, expect, vi, beforeEach, afterEach } from "vitest";
import { flushSync } from "svelte";
import { page as pageState } from "$app/state";
import {
  AlarmUrgency,
  AlertRuleSeverity,
  type ActiveExcursionResponse,
  type EffectiveAlarm,
} from "@nocturne/api-client";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import type { fakeTrackedAlarms } from "#lib/test-stubs/tracked-alarms.js";

let activeAlerts = $state<ActiveExcursionResponse[]>([]);
const calls = vi.hoisted(() => ({
  snoozes: [] as unknown[],
  seen: [] as unknown[],
  acks: [] as unknown[],
  sounds: [] as (string | null)[],
  options: [] as { urgency: unknown }[],
  stops: 0,
  dropped: false,
  vibrations: 0,
  reads: [] as unknown[],
  read: (): Promise<EffectiveAlarm | undefined> => Promise.resolve(undefined),
}));

vi.mock("#lib/api/generated/alerts.generated.remote.js", () => ({
  getActiveAlerts: () => remoteQuery(() => activeAlerts),
  acknowledgeExcursion: (arg: unknown) => {
    calls.acks.push(arg);
    return { updates: () => Promise.resolve() };
  },
  snoozeInstance: (arg: unknown) => {
    calls.snoozes.push(arg);
    return { updates: () => Promise.resolve() };
  },
  markSeen: (id: unknown) => {
    calls.seen.push(id);
    return Promise.resolve();
  },
}));

const channel = vi.hoisted(() => ({}) as { tracked: ReturnType<typeof fakeTrackedAlarms> });

vi.mock("#lib/audio/alarm-sounds.js", async () => {
  const { fakeTrackedAlarms } = await import("#lib/test-stubs/tracked-alarms.js");
  const playback = () => {
    const stop = () => {
      calls.stops++;
    };
    return { done: Promise.resolve(), stop, stopUpTo: stop };
  };
  channel.tracked = fakeTrackedAlarms(
    (id, options) => {
      calls.sounds.push(id);
      calls.options.push(options);
      return calls.dropped ? null : playback();
    },
    () => {
      calls.vibrations++;
      return playback();
    }
  );
  return {
    trackAlarm: channel.tracked.trackAlarm,
    isOutrankedByAlarm: channel.tracked.isOutrankedByAlarm,
    stopAlarmSound: () => channel.tracked.stopAll(),
  };
});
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

import CriticalAlertTakeover from "./CriticalAlertTakeover.svelte";
import TakeoverOverSheetHarness from "./TakeoverOverSheetHarness.test.svelte";
import * as alarmState from "#lib/stores/alarm-state.svelte.js";

/** The alarm the takeover tracks: alarm-state made its two at import, before any render. */
const takeoverAlarm = () => channel.tracked.alarms.at(-1)!;

function excursion(
  id: string,
  overrides: Partial<ActiveExcursionResponse> = {}
): ActiveExcursionResponse {
  return {
    id,
    ruleName: `Rule ${id}`,
    severity: AlertRuleSeverity.Critical,
    startedAt: new Date().toISOString(),
    activeInstances: [{ id: `inst-${id}` }],
    acknowledgesForEveryone: true,
    ...overrides,
  };
}

/** What the server answers for a profile that names the siren. */
const answer = (overrides: Partial<EffectiveAlarm> = {}): EffectiveAlarm => ({
  profile: { id: "urgent", name: "Urgent Low", audio: { soundId: "siren" } },
  fire: true,
  playSound: true,
  soundId: "siren",
  vibrate: true,
  vibrationPattern: [500, 100],
  maxVolume: 40,
  startVolume: 10,
  emergencyContacts: [],
  ...overrides,
});

const soundCount = (count: number) => expect.poll(() => calls.sounds).toHaveLength(count);

describe("CriticalAlertTakeover", () => {
  afterEach(() => alarmState.clear());

  beforeEach(() => {
    activeAlerts = [];
    pageState.data = {
      hasAccount: true,
      effectivePermissions: ["alerts.readwrite", "alerts.acknowledge"],
    };
    calls.snoozes = [];
    calls.seen = [];
    calls.acks = [];
    calls.sounds = [];
    calls.options = [];
    calls.stops = 0;
    calls.dropped = false;
    calls.vibrations = 0;
    calls.reads = [];
    calls.read = () => Promise.resolve(answer());
  });

  it("covers the app for a critical alert and plays the sound of the urgent profile", async () => {
    activeAlerts = [excursion("a")];

    await render(CriticalAlertTakeover);

    await expect.element(page.getByRole("alertdialog")).toBeVisible();
    await expect.element(page.getByRole("heading", { name: "Rule a" })).toBeVisible();
    await expect.poll(() => calls.sounds).toEqual(["siren"]);
    expect(calls.reads).toEqual([{ urgency: AlarmUrgency.Urgent }]);
    expect(calls.options).toMatchObject([
      {
        urgency: AlarmUrgency.Urgent,
        volume: 40,
        startVolume: 10,
        vibrate: true,
        vibrationPattern: [500, 100],
        minDurationSeconds: 60,
      },
    ]);
    expect(takeoverAlarm().up).toBe(true);
    expect(takeoverAlarm().urgency).toBe(AlarmUrgency.Urgent);
  });

  it.each([
    ["the in-app alarm is off", { fire: false }],
    ["its sound and vibration are off", { playSound: false, vibrate: false }],
  ])("still covers the app, in silence, when %s", async (_name, overrides) => {
    calls.read = () => Promise.resolve(answer(overrides));
    activeAlerts = [excursion("a")];

    await render(CriticalAlertTakeover);

    await expect.element(page.getByRole("alertdialog")).toBeVisible();
    await expect.poll(() => calls.reads).toHaveLength(1);
    await new Promise((resolve) => setTimeout(resolve));
    expect(calls.sounds).toEqual([]);
    expect(calls.vibrations).toBe(0);
    expect(takeoverAlarm().up).toBe(true);
  });

  it("vibrates without a sound when only the sound is off", async () => {
    calls.read = () => Promise.resolve(answer({ playSound: false }));
    activeAlerts = [excursion("a")];

    await render(CriticalAlertTakeover);

    await expect.poll(() => calls.vibrations).toBe(1);
    expect(calls.sounds).toEqual([]);
  });

  it.each([
    ["fails", () => Promise.reject(new Error("offline"))],
    ["has no profile", () => Promise.resolve(undefined)],
  ])("plays the urgent default at full volume when the read %s", async (_name, read) => {
    vi.spyOn(console, "error").mockImplementation(() => {});
    calls.read = read;
    activeAlerts = [excursion("a")];

    await render(CriticalAlertTakeover);

    await expect.poll(() => calls.sounds).toEqual([null]);
    expect(calls.options).toMatchObject([
      { urgency: AlarmUrgency.Urgent, volume: 100, minDurationSeconds: 60 },
    ]);
  });

  it("plays the default sound without a read for a viewer without an account", async () => {
    pageState.data = { hasAccount: false, effectivePermissions: ["alerts.read"] };
    activeAlerts = [excursion("a")];

    await render(CriticalAlertTakeover);

    await expect.poll(() => calls.sounds).toEqual([null]);
    expect(calls.options).toMatchObject([{ urgency: AlarmUrgency.Urgent, minDurationSeconds: 60 }]);
    expect(calls.reads).toEqual([]);
  });

  it("plays nothing for an alert that went before its profile was read", async () => {
    let serve = (_: EffectiveAlarm) => {};
    calls.read = () => new Promise((resolve) => (serve = resolve));
    activeAlerts = [excursion("a")];
    await render(CriticalAlertTakeover);
    await expect.poll(() => calls.reads).toHaveLength(1);

    activeAlerts = [];
    flushSync();
    serve(answer());
    await new Promise((resolve) => setTimeout(resolve));

    expect(calls.sounds).toEqual([]);
  });

  it("stops the sound of the alert it replaced when the sound was switched off since", async () => {
    activeAlerts = [excursion("a")];
    await render(CriticalAlertTakeover);
    await soundCount(1);

    calls.read = () => Promise.resolve(answer({ playSound: false, vibrate: false }));
    activeAlerts = [excursion("b")];
    flushSync();

    await expect.poll(() => calls.stops).toBe(1);
    expect(calls.sounds).toEqual(["siren"]);
  });

  it("plays its sound again from the beginning when it comes back after the in-app alarm that silenced it is dismissed", async () => {
    activeAlerts = [excursion("a")];
    await render(CriticalAlertTakeover);
    await expect.element(page.getByRole("alertdialog")).toBeVisible();

    await soundCount(1);

    takeoverAlarm().comeBack();

    expect(calls.sounds).toEqual(["siren", "siren"]);
    expect(calls.options[1]).toEqual(calls.options[0]);
    expect(calls.options[1]).toMatchObject({ minDurationSeconds: 60 });
    await expect.element(page.getByRole("alertdialog")).toBeVisible();
  });

  it("lowers its alarm when it goes, so an in-app alarm it silenced can come back", async () => {
    activeAlerts = [excursion("a")];
    await render(CriticalAlertTakeover);
    await expect.element(page.getByRole("alertdialog")).toBeVisible();

    activeAlerts = [];
    flushSync();

    expect(takeoverAlarm().up).toBe(false);
  });

  it("shows a less urgent in-app alarm as a banner in its dialog, with no sound", async () => {
    activeAlerts = [excursion("a")];
    await render(CriticalAlertTakeover);
    await expect.element(page.getByRole("alertdialog")).toBeVisible();

    await soundCount(1);

    await alarmState.trigger({ level: "warn", title: "High" });

    await expect
      .element(page.getByRole("alertdialog").getByRole("status"))
      .toMatchTextContent("Other alarm: High");
    await expect.element(page.getByRole("button", { name: "Acknowledge" })).toBeVisible();
    expect(alarmState.getActiveAlarm()).toBeNull();
    expect(calls.sounds).toEqual(["siren"]);

    await page.getByRole("button", { name: "Dismiss High" }).click();

    await expect.element(page.getByRole("status")).not.toBeInTheDocument();
    await expect.element(page.getByRole("alertdialog")).toBeVisible();
  });

  it("leaves warning and info alerts to the banner", async () => {
    activeAlerts = [
      excursion("w", { severity: AlertRuleSeverity.Warning }),
      excursion("i", { severity: AlertRuleSeverity.Info }),
    ];

    await render(CriticalAlertTakeover);

    await expect.element(page.getByRole("alertdialog")).not.toBeInTheDocument();
    expect(calls.sounds).toEqual([]);
  });

  it("stays down for an alert that is acknowledged, muted, snoozed or silent", async () => {
    activeAlerts = [
      excursion("ack", { acknowledgedAt: new Date().toISOString() }),
      excursion("mute", { mutedByCaller: true }),
      excursion("snz", { snoozedUntil: new Date(Date.now() + 600_000).toISOString() }),
      excursion("silent", { silencedAt: new Date().toISOString() }),
    ];

    await render(CriticalAlertTakeover);

    await expect.element(page.getByRole("alertdialog")).not.toBeInTheDocument();
  });

  it("acknowledges the alert shown", async () => {
    activeAlerts = [excursion("a")];

    await render(CriticalAlertTakeover);
    await page.getByRole("button", { name: "Acknowledge" }).click();

    expect(calls.acks).toEqual([{ excursionId: "a", request: {} }]);
  });

  it("labels the press Mute for me when the server says it mutes for the caller only", async () => {
    activeAlerts = [excursion("a", { acknowledgesForEveryone: false })];

    await render(CriticalAlertTakeover);

    await expect.element(page.getByRole("button", { name: "Mute for me" })).toBeVisible();
    expect(page.getByRole("button", { name: "Acknowledge" }).elements()).toHaveLength(0);
  });

  it("labels the press Acknowledge when the server says so, whatever the page's permissions", async () => {
    pageState.data = { hasAccount: true, effectivePermissions: ["alerts.read"] };
    activeAlerts = [excursion("a", { acknowledgesForEveryone: true })];

    await render(CriticalAlertTakeover);

    await expect.element(page.getByRole("button", { name: "Acknowledge" })).toBeVisible();
  });

  it("snoozes the excursion's instance", async () => {
    activeAlerts = [excursion("a")];

    await render(CriticalAlertTakeover);
    await page.getByRole("button", { name: "Snooze for 30 minutes" }).click();

    expect(calls.snoozes).toEqual([{ instanceId: "inst-a", request: { minutes: 30 } }]);
  });

  it("offers a share or guest link only Seen", async () => {
    pageState.data = { hasAccount: false, effectivePermissions: ["alerts.read"] };
    activeAlerts = [excursion("g")];

    await render(CriticalAlertTakeover);
    await page.getByRole("button", { name: "Seen" }).click();

    expect(calls.seen).toEqual(["g"]);
    expect(page.getByRole("button", { name: /Snooze for/ }).elements()).toHaveLength(0);
    await expect.element(page.getByRole("alertdialog")).not.toBeInTheDocument();
  });

  it("goes, and stops the sound, when the server closes the alert", async () => {
    activeAlerts = [excursion("a")];

    await render(CriticalAlertTakeover);
    await expect.element(page.getByRole("alertdialog")).toBeVisible();
    await soundCount(1);

    activeAlerts = [];
    flushSync();

    await expect.element(page.getByRole("alertdialog")).not.toBeInTheDocument();
    expect(calls.stops).toBe(1);
  });

  it("still covers the app and goes cleanly when its sound is dropped", async () => {
    calls.dropped = true;
    activeAlerts = [excursion("a")];

    await render(CriticalAlertTakeover);
    await expect.element(page.getByRole("alertdialog")).toBeVisible();
    await soundCount(1);

    activeAlerts = [];
    flushSync();

    await expect.element(page.getByRole("alertdialog")).not.toBeInTheDocument();
    expect(calls.stops).toBe(0);
  });

  it("plays the sound once for each alert, not on each poll", async () => {
    activeAlerts = [excursion("a")];

    await render(CriticalAlertTakeover);
    await soundCount(1);

    activeAlerts = [excursion("a")];
    flushSync();
    await new Promise((resolve) => setTimeout(resolve));

    expect(calls.sounds).toEqual(["siren"]);
    expect(calls.reads).toHaveLength(1);
  });

  it("names how many other critical alerts wait behind the one shown", async () => {
    activeAlerts = [excursion("a"), excursion("b"), excursion("c")];

    await render(CriticalAlertTakeover);

    await expect.element(page.getByText("2 more critical alerts")).toBeVisible();
  });

  it("starts focus on the heading, so a keystroke in flight presses nothing, and keeps Tab in the dialog", async () => {
    const behind = document.createElement("button");
    behind.textContent = "Page behind";
    document.body.append(behind);
    activeAlerts = [excursion("a")];

    await render(CriticalAlertTakeover);

    await expect.element(page.getByRole("heading", { name: "Rule a" })).toHaveFocus();
    await userEvent.keyboard("{Enter}");
    await userEvent.keyboard(" ");
    expect(calls.acks).toEqual([]);
    expect(calls.snoozes).toEqual([]);
    await expect.element(page.getByRole("alertdialog")).toBeVisible();

    await userEvent.tab();
    await expect.element(page.getByRole("button", { name: "Acknowledge" })).toHaveFocus();
    for (let i = 0; i < 8; i++) {
      await userEvent.tab();
      expect(document.activeElement).not.toBe(behind);
    }
    behind.remove();
  });

  it("moves focus back to the heading when a new alert replaces the one shown", async () => {
    activeAlerts = [excursion("a")];

    await render(CriticalAlertTakeover);
    await userEvent.tab();
    await expect.element(page.getByRole("button", { name: "Acknowledge" })).toHaveFocus();

    activeAlerts = [excursion("b")];
    flushSync();

    await expect.element(page.getByRole("heading", { name: "Rule b" })).toHaveFocus();
  });

  it("stays up when Escape is pressed", async () => {
    activeAlerts = [excursion("a")];

    await render(CriticalAlertTakeover);
    await expect.element(page.getByRole("alertdialog")).toBeVisible();

    await userEvent.keyboard("{Escape}");
    await userEvent.keyboard("{Escape}");

    await expect.element(page.getByRole("alertdialog")).toBeVisible();
  });

  describe("while a sheet is open on a phone", () => {
    beforeEach(() => page.viewport(390, 844));
    afterEach(() => page.viewport(414, 896));

    it.each([
      { button: "Acknowledge", recorded: () => calls.acks },
      { button: "Snooze for 15 minutes", recorded: () => calls.snoozes },
    ])("takes a press on $button", async ({ button, recorded }) => {
      await render(TakeoverOverSheetHarness);
      // The sheet's scroll lock turns pointer events off on the body.
      await expect.poll(() => document.body.style.pointerEvents).toBe("none");
      activeAlerts = [excursion("a")];
      flushSync();
      await expect.element(page.getByRole("alertdialog")).toBeVisible();

      await page.getByRole("button", { name: button }).click({ timeout: 3000 });

      expect(recorded()).toHaveLength(1);
    });

    it("takes the same press with the sheet closed", async () => {
      await render(TakeoverOverSheetHarness, { sheetOpen: false });
      activeAlerts = [excursion("a")];
      flushSync();

      await page.getByRole("button", { name: "Acknowledge" }).click({ timeout: 3000 });

      expect(calls.acks).toHaveLength(1);
    });
  });
});
