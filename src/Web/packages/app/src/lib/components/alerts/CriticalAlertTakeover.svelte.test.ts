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
import { remoteCommand, remoteQuery } from "#lib/test-stubs/remote-resource.js";
import type { fakeTrackedAlarms } from "#lib/test-stubs/tracked-alarms.js";

let activeAlerts = $state<ActiveExcursionResponse[]>([]);
const calls = vi.hoisted(() => ({
  snoozes: [] as unknown[],
  seen: [] as unknown[],
  acks: [] as unknown[],
  sounds: [] as (string | null)[],
  options: [] as { urgency: unknown }[],
  stops: 0,
  stopAlls: 0,
  dropped: false,
  vibrations: 0,
  reads: [] as unknown[],
  read: (): Promise<EffectiveAlarm | undefined> => Promise.resolve(undefined),
  refreshes: 0,
  answer: () => Promise.resolve() as Promise<void>,
}));

vi.mock("#lib/api/generated/alerts.generated.remote.js", () => ({
  getActiveAlerts: () =>
    remoteQuery(() => activeAlerts, {
      refresh: () => {
        calls.refreshes++;
        return Promise.resolve();
      },
    }),
  acknowledgeExcursion: remoteCommand((arg) => {
    calls.acks.push(arg);
    return calls.answer();
  }),
  snoozeInstance: remoteCommand((arg) => {
    calls.snoozes.push(arg);
    return calls.answer();
  }),
  markSeen: (id: unknown) => {
    calls.seen.push(id);
    return calls.answer();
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
    stopAlarmSound: () => {
      calls.stopAlls++;
      channel.tracked.stopAll();
    },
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
    calls.stopAlls = 0;
    calls.dropped = false;
    calls.vibrations = 0;
    calls.reads = [];
    calls.read = () => Promise.resolve(answer());
    calls.refreshes = 0;
    calls.answer = () => Promise.resolve();
  });

  it("covers the app for a critical alert and plays the sound of the urgent profile", async () => {
    activeAlerts = [excursion("a")];

    await render(CriticalAlertTakeover);

    await expect.element(page.getByRole("alertdialog")).toBeVisible();
    await expect.element(page.getByRole("heading", { name: "Rule a" })).toBeVisible();
    await expect.poll(() => calls.sounds).toEqual(["siren"]);
    expect(calls.reads).toEqual([{ urgency: AlarmUrgency.Urgent, ruleAlert: true }]);
    expect(calls.options).toMatchObject([
      {
        urgency: AlarmUrgency.Urgent,
        volume: 40,
        startVolume: 10,
        vibrate: true,
        vibrationPattern: [500, 100],
        untilStopped: true,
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
      { urgency: AlarmUrgency.Urgent, volume: 100, untilStopped: true },
    ]);
  });

  it("plays the default sound without a read for a viewer without an account", async () => {
    pageState.data = { hasAccount: false, effectivePermissions: ["alerts.read"] };
    activeAlerts = [excursion("a")];

    await render(CriticalAlertTakeover);

    await expect.poll(() => calls.sounds).toEqual([null]);
    expect(calls.options).toMatchObject([{ urgency: AlarmUrgency.Urgent, untilStopped: true }]);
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
    expect(calls.options[1]).toMatchObject({ untilStopped: true });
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

  it("snoozes the alert it shows, not one that waits behind it", async () => {
    activeAlerts = [excursion("a"), excursion("b")];

    await render(CriticalAlertTakeover);
    await expect.element(page.getByRole("heading", { name: "Rule a" })).toBeVisible();
    await page.getByRole("button", { name: "Snooze for 15 minutes" }).click();

    expect(calls.snoozes).toEqual([{ instanceId: "inst-a", request: { minutes: 15 } }]);
  });

  it("shows the next critical alert, with its sound, once the one shown is acknowledged", async () => {
    activeAlerts = [excursion("a"), excursion("b")];

    await render(CriticalAlertTakeover);
    await soundCount(1);
    await page.getByRole("button", { name: "Acknowledge" }).click();

    await expect.element(page.getByRole("heading", { name: "Rule b" })).toBeVisible();
    await expect.poll(() => calls.sounds).toEqual(["siren", "siren"]);
    expect(takeoverAlarm().up).toBe(true);
  });

  it("keeps counting the age of the alert while no poll answers", async () => {
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval", "Date"] });
    try {
      vi.setSystemTime(new Date("2026-04-28T03:20:00Z"));
      activeAlerts = [excursion("a", { startedAt: "2026-04-28T03:15:00Z" })];
      await render(CriticalAlertTakeover);
      await expect.element(page.getByText("5m ago")).toBeVisible();

      vi.advanceTimersByTime(3 * 60_000);
      flushSync();

      await expect.element(page.getByText("8m ago")).toBeVisible();
    } finally {
      vi.useRealTimers();
    }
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

  it("stops the sound when the page that holds it goes, as at sign-out", async () => {
    activeAlerts = [excursion("a")];
    const { unmount } = await render(CriticalAlertTakeover);
    await expect.element(page.getByRole("alertdialog")).toBeVisible();
    await soundCount(1);

    await unmount();

    expect(takeoverAlarm().up).toBe(false);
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

  describe("an answer", () => {
    /** Presses `button`, which the server has not answered yet, and gives the way to answer it. */
    async function press(button: string) {
      vi.spyOn(console, "error").mockImplementation(() => {});
      const { promise, resolve, reject } = Promise.withResolvers<void>();
      calls.answer = () => promise;
      await render(CriticalAlertTakeover);
      await soundCount(1);
      await page.getByRole("button", { name: button }).click();
      return { resolve, reject };
    }

    afterEach(() => vi.restoreAllMocks());

    it.each([
      ["Acknowledge", true],
      ["Snooze for 15 minutes", true],
      ["Seen", false],
    ])(
      "%s stops the sound at once, and stays silent and says so when it fails",
      async (name, hasAccount) => {
        pageState.data = { ...pageState.data, hasAccount };
        activeAlerts = [excursion("a")];
        const { reject } = await press(name);

        expect(calls.stopAlls).toBeGreaterThan(0);
        const stopped = calls.stopAlls;
        await expect.element(page.getByRole("alert")).not.toBeInTheDocument();
        reject(new Error("offline"));

        await expect
          .element(page.getByRole("alert"))
          .toMatchTextContent(/could not record.*5 minutes/);
        // Acknowledge lowered the alarm for a moment, which can bring an alarm under this screen back.
        if (name === "Acknowledge") expect(calls.stopAlls).toBeGreaterThan(stopped);
        await expect.element(page.getByRole("alertdialog")).toBeVisible();
        activeAlerts = [excursion("a")];
        flushSync();
        expect(calls.sounds).toEqual([hasAccount ? "siren" : null]);
        expect(takeoverAlarm().up).toBe(true);
      }
    );

    it("lets the alert sound again when its snooze ends", async () => {
      activeAlerts = [excursion("a")];
      const { resolve } = await press("Snooze for 15 minutes");
      activeAlerts = [excursion("a", { snoozedUntil: new Date().toISOString() })];
      resolve();
      await expect.element(page.getByRole("alertdialog")).not.toBeInTheDocument();
      await vi.waitFor(() => expect(takeoverAlarm().up).toBe(false));

      activeAlerts = [excursion("a")];
      flushSync();

      await expect.element(page.getByRole("alertdialog")).toBeVisible();
      await expect.poll(() => calls.sounds).toEqual(["siren", "siren"]);
      await expect.element(page.getByRole("alert")).not.toBeInTheDocument();
    });

    it.each(["Acknowledge", "Snooze for 15 minutes"])(
      "shows and sounds an alert nobody answered while %s of another one fails",
      async (name) => {
        activeAlerts = [excursion("a"), excursion("b")];
        const { reject } = await press(name);
        expect(JSON.stringify([calls.acks, calls.snoozes])).toMatch(/"(inst-)?a"/);
        await expect.element(page.getByRole("heading", { name: "Rule b" })).toBeVisible();
        // A second tap of the same press must not answer the alert that took its place.
        for (const button of ["Acknowledge", "Snooze for 15 minutes"])
          await expect.element(page.getByRole("button", { name: button })).toBeDisabled();
        const stopped = calls.stopAlls;
        reject(new Error("offline"));
        await vi.waitFor(() => expect(console.error).toHaveBeenCalled());
        flushSync();

        await expect.element(page.getByRole("heading", { name: "Rule b" })).toBeVisible();
        await expect.poll(() => calls.sounds).toEqual(["siren", "siren"]);
        expect(calls.stopAlls).toBe(stopped);
        await expect.element(page.getByRole("alert")).not.toBeInTheDocument();

        // An in-app alarm took the sound, then b ends: a is back, quiet, under that alarm.
        takeoverAlarm().wait(AlarmUrgency.Urgent);
        activeAlerts = [excursion("a")];
        flushSync();
        await expect.element(page.getByRole("heading", { name: "Rule a" })).toBeVisible();
        expect(calls.stopAlls).toBe(stopped);
      }
    );

    it("lets a person silence the next alert while the server never answers the first", async () => {
      const timers = vi.spyOn(globalThis, "setTimeout");
      activeAlerts = [excursion("a"), excursion("b")];
      const { reject } = await press("Snooze for 15 minutes");
      const snooze = page.getByRole("button", { name: "Snooze for 15 minutes" });
      await expect.element(snooze).toBeDisabled();
      await expect.poll(() => calls.sounds).toEqual(["siren", "siren"]);

      const overdue = timers.mock.calls.find(([, ms]) => ms === 10_000)?.[0] as () => void;
      overdue();
      const stopped = calls.stopAlls;
      const first = calls.answer;
      calls.answer = () => new Promise(() => {});
      await snooze.click();

      expect(calls.snoozes).toHaveLength(2);
      expect(calls.stopAlls).toBeGreaterThan(stopped);
      await expect.element(snooze).toBeDisabled();
      reject(new Error("offline"));
      await first().catch(() => {});
      await vi.waitFor(() => expect(console.error).toHaveBeenCalled());
      flushSync();
      await expect.element(snooze).toBeDisabled();
    });

    it("sounds again 5 minutes after an answer that was not recorded", async () => {
      const quiet = vi.spyOn(globalThis, "setTimeout");
      activeAlerts = [excursion("a")];
      const { reject } = await press("Snooze for 15 minutes");
      reject(new Error("offline"));
      await expect.element(page.getByRole("alert")).toBeVisible();
      const end = quiet.mock.calls.find(([, ms]) => ms === 300_000)?.[0] as () => void;
      expect(calls.sounds).toEqual(["siren"]);

      end();
      flushSync();

      await expect.poll(() => calls.sounds).toEqual(["siren", "siren"]);
      await expect.element(page.getByRole("alert")).not.toBeInTheDocument();
    });
  });

  it.each([
    ["silent", { playSound: false, vibrate: false }, 0],
    ["only vibrating", { playSound: false, vibrate: true }, 2],
  ])(
    "is %s again when an alert answered so returns and its read fails, and sounds a new one",
    async (_name, overrides, vibrations) => {
      vi.spyOn(console, "error").mockImplementation(() => {});
      calls.read = () => Promise.resolve(answer(overrides));
      activeAlerts = [excursion("a")];
      calls.answer = () => Promise.reject(new Error("offline"));
      const quiet = vi.spyOn(globalThis, "setTimeout");
      await render(CriticalAlertTakeover);
      await expect.poll(() => calls.reads).toHaveLength(1);
      await page.getByRole("button", { name: "Snooze for 15 minutes" }).click();
      await expect.element(page.getByRole("alert")).toBeVisible();
      const end = quiet.mock.calls.find(([, ms]) => ms === 300_000)?.[0] as () => void;
      quiet.mockRestore();

      calls.read = () => Promise.reject(new Error("offline"));
      end();
      flushSync();
      await expect.poll(() => calls.reads).toHaveLength(2);
      await new Promise((resolve) => setTimeout(resolve, 20));
      expect(calls.sounds).toEqual([]);
      expect(calls.vibrations).toBe(vibrations);

      activeAlerts = [excursion("b")];
      flushSync();
      await expect.poll(() => calls.sounds).toEqual([null]);
    }
  );

  it("reads the alerts on in a hidden tab only while an alert is up, so an answer elsewhere stops it", async () => {
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval"] });
    const hidden = vi.spyOn(document, "hidden", "get").mockReturnValue(true);
    try {
      activeAlerts = [excursion("a")];
      await render(CriticalAlertTakeover);
      calls.refreshes = 0;
      vi.advanceTimersByTime(30_000);
      expect(calls.refreshes).toBe(3);

      hidden.mockReturnValue(false);
      vi.advanceTimersByTime(30_000);
      expect(calls.refreshes).toBe(3);

      hidden.mockReturnValue(true);
      activeAlerts = [];
      flushSync();
      vi.advanceTimersByTime(30_000);
      expect(calls.refreshes).toBe(3);
    } finally {
      vi.useRealTimers();
      hidden.mockRestore();
    }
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
