import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  AlarmUrgency,
  type AlarmProfileConfiguration,
} from "#lib/api/index.js";

const mocks = vi.hoisted(() => ({
  read: vi.fn(),
  play: vi.fn(),
  stop: vi.fn(),
}));

vi.mock("$app/env", () => ({
  browser: true,
  building: false,
  dev: false,
  version: "test",
}));
vi.mock("#lib/audio/alarm-sounds.js", () => ({
  playAlarmSound: mocks.play,
  stopAlarmSound: mocks.stop,
}));
vi.mock("#lib/api/generated/uiSettings.generated.remote.js", () => ({
  getEffectiveAlarmProfile: (args: unknown) => {
    let current: unknown;
    return {
      refresh: async () => {
        current = await mocks.read(args);
      },
      get current() {
        return current;
      },
    };
  },
}));

import * as alarmState from "./alarm-state.svelte";

const profile = (
  overrides: Partial<AlarmProfileConfiguration> = {}
): AlarmProfileConfiguration => ({
  id: "night-low",
  name: "Night low",
  audio: {
    enabled: true,
    soundId: "my-sound",
    maxVolume: 60,
    ascendingVolume: true,
    startVolume: 10,
    ascendDurationSeconds: 20,
  },
  vibration: { enabled: false },
  visual: { screenFlash: false },
  snooze: { defaultMinutes: 7, options: [5, 10] },
  ...overrides,
});

const urgentEvent = {
  level: "urgent",
  title: "Urgent low",
  message: "BG Now: 54 mg/dL",
};

describe("alarm-state", () => {
  beforeEach(() => {
    vi.useFakeTimers();
    vi.spyOn(console, "error").mockImplementation(() => {});
    mocks.read.mockReset();
    mocks.play.mockReset();
    mocks.stop.mockReset();
  });

  afterEach(() => {
    alarmState.clear();
    vi.useRealTimers();
    vi.restoreAllMocks();
  });

  it("plays the sound and volume of the profile the server picked for an urgent alarm", async () => {
    mocks.read.mockResolvedValue(profile());

    await alarmState.trigger(urgentEvent);

    expect(mocks.read).toHaveBeenCalledWith({ urgency: AlarmUrgency.Urgent });
    expect(mocks.play).toHaveBeenCalledWith("my-sound", {
      volume: 60,
      ascending: true,
      startVolume: 10,
      ascendDurationSeconds: 20,
      vibrate: false,
    });
    expect(alarmState.getActiveAlarm()?.profile?.id).toBe("night-low");
  });

  it("asks for the warning profile on a warn alarm", async () => {
    mocks.read.mockResolvedValue(profile());

    await alarmState.trigger({ level: "warn", title: "Low" });

    expect(mocks.read).toHaveBeenCalledWith({ urgency: AlarmUrgency.Warning });
  });

  it("shows the overlay before the profile arrives and plays nothing until it does", async () => {
    let arrive: (p: AlarmProfileConfiguration) => void = () => {};
    mocks.read.mockReturnValue(new Promise((resolve) => (arrive = resolve)));

    const pending = alarmState.trigger(urgentEvent);

    expect(alarmState.getActiveAlarm()?.event).toEqual(urgentEvent);
    expect(alarmState.getActiveAlarm()?.profile).toBeNull();
    expect(mocks.play).not.toHaveBeenCalled();

    arrive(profile());
    await pending;

    expect(mocks.play).toHaveBeenCalledTimes(1);
  });

  it("still sounds the generic alarm at full volume when the read fails", async () => {
    mocks.read.mockRejectedValue(new Error("offline"));

    await alarmState.trigger(urgentEvent);

    expect(mocks.play).toHaveBeenCalledWith("alarm-default", { volume: 100 });
    expect(alarmState.getActiveAlarm()?.event).toEqual(urgentEvent);
    expect(console.error).toHaveBeenCalled();
  });

  it("plays nothing for a profile whose audio is off", async () => {
    mocks.read.mockResolvedValue(profile({ audio: { enabled: false } }));

    await alarmState.trigger(urgentEvent);

    expect(mocks.play).not.toHaveBeenCalled();
  });

  it("snoozes for the picked profile's default minutes on dismiss", async () => {
    mocks.read.mockResolvedValue(profile());
    await alarmState.trigger(urgentEvent);

    alarmState.dismiss();

    expect(alarmState.getActiveAlarm()).toBeNull();
    vi.advanceTimersByTime(7 * 60_000 - 1);
    expect(alarmState.getIsSnoozed()).toBe(true);
    vi.advanceTimersByTime(1);
    expect(alarmState.getIsSnoozed()).toBe(false);
  });

  it("snoozes for 15 minutes on dismiss when the read failed", async () => {
    mocks.read.mockRejectedValue(new Error("offline"));
    await alarmState.trigger(urgentEvent);

    alarmState.dismiss();

    vi.advanceTimersByTime(15 * 60_000 - 1);
    expect(alarmState.getIsSnoozed()).toBe(true);
    vi.advanceTimersByTime(1);
    expect(alarmState.getIsSnoozed()).toBe(false);
  });

  it("does not sound an alarm dismissed before its profile arrived", async () => {
    let arrive: (p: AlarmProfileConfiguration) => void = () => {};
    mocks.read.mockReturnValue(new Promise((resolve) => (arrive = resolve)));
    const pending = alarmState.trigger(urgentEvent);

    alarmState.dismiss();
    arrive(profile());
    await pending;

    expect(mocks.play).not.toHaveBeenCalled();
    expect(alarmState.getActiveAlarm()).toBeNull();
  });

  it("ignores a new alarm while snoozed", async () => {
    mocks.read.mockResolvedValue(profile());
    await alarmState.trigger(urgentEvent);
    alarmState.dismiss();
    mocks.read.mockClear();

    await alarmState.trigger(urgentEvent);

    expect(mocks.read).not.toHaveBeenCalled();
    expect(alarmState.getActiveAlarm()).toBeNull();
  });
});
