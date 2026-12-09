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

  it("sounds the generic alarm when the read does not answer within the deadline", async () => {
    mocks.read.mockReturnValue(new Promise(() => {}));

    const pending = alarmState.trigger(urgentEvent);
    await vi.advanceTimersByTimeAsync(4999);
    expect(mocks.play).not.toHaveBeenCalled();
    await vi.advanceTimersByTimeAsync(1);
    await pending;

    expect(mocks.play).toHaveBeenCalledTimes(1);
    expect(mocks.play).toHaveBeenCalledWith("alarm-default", { volume: 100 });
    expect(alarmState.getActiveAlarm()?.profile).toBeNull();
    alarmState.dismiss();
    vi.advanceTimersByTime(15 * 60_000 - 1);
    expect(alarmState.getIsSnoozed()).toBe(true);
  });

  it("sounds the carried profile again when the re-read of a continuing alarm does not answer", async () => {
    mocks.read.mockResolvedValueOnce(profile());
    await alarmState.trigger(urgentEvent);
    mocks.play.mockClear();
    mocks.read.mockReturnValue(new Promise(() => {}));

    const pending = alarmState.trigger(urgentEvent);
    await vi.advanceTimersByTimeAsync(5000);
    await pending;

    expect(alarmState.getActiveAlarm()?.profile?.id).toBe("night-low");
    expect(mocks.play).toHaveBeenCalledTimes(1);
    expect(mocks.play).toHaveBeenCalledWith("my-sound", {
      volume: 60,
      ascending: true,
      startVolume: 10,
      ascendDurationSeconds: 20,
      vibrate: false,
    });
  });

  it("sounds the carried profile again when the re-read of a continuing alarm fails", async () => {
    mocks.read.mockResolvedValueOnce(profile());
    await alarmState.trigger(urgentEvent);
    mocks.play.mockClear();
    mocks.read.mockRejectedValue(new Error("offline"));

    await alarmState.trigger(urgentEvent);

    expect(alarmState.getActiveAlarm()?.profile?.id).toBe("night-low");
    expect(mocks.play).toHaveBeenCalledTimes(1);
    expect(mocks.play).toHaveBeenCalledWith("my-sound", {
      volume: 60,
      ascending: true,
      startVolume: 10,
      ascendDurationSeconds: 20,
      vibrate: false,
    });
  });

  it("does not throw when the sound cannot be played", async () => {
    mocks.read.mockResolvedValue(profile());
    mocks.play.mockRejectedValue(new Error("audio context"));

    await expect(alarmState.trigger(urgentEvent)).resolves.toBeUndefined();

    expect(console.error).toHaveBeenCalled();
  });

  it("ignores an answer that arrives after the deadline", async () => {
    let arrive: (p: AlarmProfileConfiguration) => void = () => {};
    mocks.read.mockReturnValue(new Promise((resolve) => (arrive = resolve)));
    const pending = alarmState.trigger(urgentEvent);
    await vi.advanceTimersByTimeAsync(5000);
    await pending;

    arrive(profile());
    await vi.advanceTimersByTimeAsync(0);

    expect(mocks.play).toHaveBeenCalledTimes(1);
    expect(alarmState.getActiveAlarm()?.profile).toBeNull();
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

  describe("while the profile is being read", () => {
    const held = () => {
      let arrive: (p: AlarmProfileConfiguration) => void = () => {};
      const read = new Promise<AlarmProfileConfiguration>(
        (resolve) => (arrive = resolve)
      );
      return { read, arrive: (p: AlarmProfileConfiguration) => arrive(p) };
    };

    it("keeps the previous profile for a new alarm of the same urgency", async () => {
      mocks.read.mockResolvedValueOnce(profile());
      await alarmState.trigger(urgentEvent);
      const second = held();
      mocks.read.mockReturnValueOnce(second.read);

      const pending = alarmState.trigger(urgentEvent);

      expect(alarmState.getActiveAlarm()?.profile?.id).toBe("night-low");
      alarmState.dismiss();
      vi.advanceTimersByTime(7 * 60_000 - 1);
      expect(alarmState.getIsSnoozed()).toBe(true);
      vi.advanceTimersByTime(1);
      expect(alarmState.getIsSnoozed()).toBe(false);
      second.arrive(profile());
      await pending;
    });

    it("drops the previous profile for a new alarm of the other urgency", async () => {
      mocks.read.mockResolvedValueOnce(profile());
      await alarmState.trigger(urgentEvent);
      const second = held();
      mocks.read.mockReturnValueOnce(second.read);

      const pending = alarmState.trigger({ level: "warn", title: "Low" });

      expect(alarmState.getActiveAlarm()?.profile).toBeNull();
      alarmState.dismiss();
      vi.advanceTimersByTime(15 * 60_000 - 1);
      expect(alarmState.getIsSnoozed()).toBe(true);
      vi.advanceTimersByTime(1);
      expect(alarmState.getIsSnoozed()).toBe(false);
      second.arrive(profile());
      await pending;
    });

    it("ignores the profile of an earlier alarm that is read after a later one", async () => {
      const first = held();
      const second = held();
      mocks.read
        .mockReturnValueOnce(first.read)
        .mockReturnValueOnce(second.read);
      const a = alarmState.trigger(urgentEvent);
      const b = alarmState.trigger({ level: "warn", title: "Low" });

      second.arrive(
        profile({ id: "warning", audio: { enabled: true, soundId: "b-sound" } })
      );
      await b;
      first.arrive(
        profile({ id: "urgent", audio: { enabled: true, soundId: "a-sound" } })
      );
      await a;

      expect(alarmState.getActiveAlarm()?.profile?.id).toBe("warning");
      expect(alarmState.getActiveAlarm()?.event.level).toBe("warn");
      expect(mocks.play).toHaveBeenCalledTimes(1);
      expect(mocks.play.mock.calls[0][0]).toBe("b-sound");
    });
  });

  it("reads the bridge level as an urgency", () => {
    expect(alarmState.urgencyOf({ level: "urgent" })).toBe(AlarmUrgency.Urgent);
    expect(alarmState.urgencyOf({ level: "warn" })).toBe(AlarmUrgency.Warning);
    expect(alarmState.urgencyOf({ level: "warning" })).toBe(
      AlarmUrgency.Warning
    );
  });

  it("snoozes for the minutes given and silences the alarm", async () => {
    mocks.read.mockResolvedValue(profile());
    await alarmState.trigger(urgentEvent);

    alarmState.snooze(10);

    expect(mocks.stop).toHaveBeenCalled();
    expect(alarmState.getActiveAlarm()).toBeNull();
    vi.advanceTimersByTime(10 * 60_000 - 1);
    expect(alarmState.getIsSnoozed()).toBe(true);
    vi.advanceTimersByTime(1);
    expect(alarmState.getIsSnoozed()).toBe(false);
  });

  it("holds a snooze until its end even when the timer has not fired", async () => {
    mocks.read.mockResolvedValue(profile());
    await alarmState.trigger(urgentEvent);
    alarmState.snooze(10);
    mocks.read.mockClear();

    vi.setSystemTime(Date.now() + 10 * 60_000 - 1);
    await alarmState.trigger(urgentEvent);
    expect(mocks.read).not.toHaveBeenCalled();

    vi.setSystemTime(Date.now() + 1);
    await alarmState.trigger(urgentEvent);
    expect(mocks.read).toHaveBeenCalledTimes(1);
    expect(alarmState.getIsSnoozed()).toBe(false);
    expect(alarmState.getActiveAlarm()).not.toBeNull();
  });

  it("clears the alarm, its sound and any snooze, and drops a profile still being read", async () => {
    mocks.read.mockResolvedValue(profile());
    await alarmState.trigger(urgentEvent);
    alarmState.dismiss();
    expect(alarmState.getIsSnoozed()).toBe(true);
    mocks.stop.mockClear();

    alarmState.clear();

    expect(mocks.stop).toHaveBeenCalled();
    expect(alarmState.getIsSnoozed()).toBe(false);
    expect(alarmState.getActiveAlarm()).toBeNull();

    let arrive: (p: AlarmProfileConfiguration) => void = () => {};
    mocks.read.mockReturnValueOnce(
      new Promise((resolve) => (arrive = resolve))
    );
    mocks.play.mockClear();
    const pending = alarmState.trigger(urgentEvent);
    alarmState.clear();
    arrive(profile());
    await pending;
    expect(mocks.play).not.toHaveBeenCalled();
    expect(alarmState.getActiveAlarm()).toBeNull();
  });

  it("vibrates when the profile asks, and falls back to the generic sound id", async () => {
    mocks.read.mockResolvedValue(
      profile({
        audio: { enabled: true, maxVolume: 40 },
        vibration: { enabled: true },
      })
    );

    await alarmState.trigger(urgentEvent);

    expect(mocks.play).toHaveBeenCalledWith(
      "alarm-default",
      expect.objectContaining({ volume: 40, vibrate: true })
    );
  });

  describe("screen flash", () => {
    it("toggles at the profile's interval until the alarm is dismissed", async () => {
      mocks.read.mockResolvedValue(
        profile({ visual: { screenFlash: true, flashIntervalMs: 500 } })
      );
      await alarmState.trigger(urgentEvent);

      expect(alarmState.getIsFlashing()).toBe(false);
      vi.advanceTimersByTime(500);
      expect(alarmState.getIsFlashing()).toBe(true);
      vi.advanceTimersByTime(500);
      expect(alarmState.getIsFlashing()).toBe(false);
      vi.advanceTimersByTime(500);
      expect(alarmState.getIsFlashing()).toBe(true);

      alarmState.dismiss();

      expect(alarmState.getIsFlashing()).toBe(false);
      vi.advanceTimersByTime(5000);
      expect(alarmState.getIsFlashing()).toBe(false);
    });

    it("starts while the sound is still playing", async () => {
      mocks.play.mockReturnValue(new Promise(() => {}));
      mocks.read.mockResolvedValue(
        profile({ visual: { screenFlash: true, flashIntervalMs: 500 } })
      );
      await alarmState.trigger(urgentEvent);

      vi.advanceTimersByTime(500);
      expect(alarmState.getIsFlashing()).toBe(true);
    });

    it("toggles every second when the profile gives no interval", async () => {
      mocks.read.mockResolvedValue(profile({ visual: { screenFlash: true } }));
      await alarmState.trigger(urgentEvent);

      vi.advanceTimersByTime(999);
      expect(alarmState.getIsFlashing()).toBe(false);
      vi.advanceTimersByTime(1);
      expect(alarmState.getIsFlashing()).toBe(true);
    });

    it("never flashes for a profile without screen flash", async () => {
      mocks.read.mockResolvedValue(
        profile({ visual: { screenFlash: false, flashIntervalMs: 500 } })
      );
      await alarmState.trigger(urgentEvent);

      vi.advanceTimersByTime(5000);

      expect(alarmState.getIsFlashing()).toBe(false);
    });

    it("stops flashing when the alarm is cleared", async () => {
      mocks.read.mockResolvedValue(
        profile({ visual: { screenFlash: true, flashIntervalMs: 500 } })
      );
      await alarmState.trigger(urgentEvent);
      vi.advanceTimersByTime(500);

      alarmState.clear();

      expect(alarmState.getIsFlashing()).toBe(false);
      vi.advanceTimersByTime(500);
      expect(alarmState.getIsFlashing()).toBe(false);
    });
  });
});
