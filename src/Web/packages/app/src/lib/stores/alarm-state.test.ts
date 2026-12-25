import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { fakeTrackedAlarms } from "#lib/test-stubs/tracked-alarms.js";
import {
  AlarmUrgency,
  type AlarmProfileConfiguration,
  type EffectiveAlarm,
} from "#lib/api/index.js";

const mocks = vi.hoisted(() => ({
  read: vi.fn(),
  play: vi.fn(),
  vibrate: vi.fn(),
  stop: vi.fn(),
}));
const channel = vi.hoisted(() => ({}) as { tracked: ReturnType<typeof fakeTrackedAlarms> });

vi.mock("$app/env", () => ({
  browser: true,
  building: false,
  dev: false,
  version: "test",
}));
vi.mock("#lib/audio/alarm-sounds.js", async () => {
  const { fakeTrackedAlarms } = await import("#lib/test-stubs/tracked-alarms.js");
  channel.tracked = fakeTrackedAlarms(
    (soundId, options) => mocks.play(soundId, options),
    (options) => mocks.vibrate(options)
  );
  return {
    trackAlarm: channel.tracked.trackAlarm,
    isOutrankedByAlarm: channel.tracked.isOutrankedByAlarm,
    stopAlarmSound: () => {
      mocks.stop();
      channel.tracked.stopAll();
    },
  };
});
// A test that answers with a bare profile gets an alarm that fires with sound, at the sound,
// volumes and vibration the profile stores, with the global volume at 100. Unlike the server, it
// serves no urgency default for a profile that names no sound.
vi.mock("#lib/api/generated/uiSettings.generated.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getEffectiveAlarm: (args: unknown) => {
      let current: unknown;
      return remoteQuery(() => current, {
        refresh: async () => {
          const read = await mocks.read(args);
          current =
            read && "fire" in read
              ? read
              : {
                  profile: read,
                  fire: true,
                  playSound: true,
                  soundId: read?.audio?.soundId,
                  vibrate: read?.vibration?.enabled,
                  maxVolume: read?.audio?.maxVolume,
                  startVolume: read?.audio?.startVolume,
                  emergencyContacts: [],
                };
        },
      });
    },
  };
});

import * as alarmState from "./alarm-state.svelte";

const playback = (done: Promise<void> = Promise.resolve()) => ({
  done,
  stop: vi.fn(),
  stopUpTo: vi.fn(),
});

/** The handle of the last playback the state started through `mock`. */
const lastPlayback = (mock: typeof mocks.play = mocks.play): ReturnType<typeof playback> =>
  mock.mock.results.at(-1)?.value;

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

const warnEvent = { level: "warn", title: "Low" };

const answer = (overrides: Partial<EffectiveAlarm> = {}): EffectiveAlarm => ({
  profile: profile(),
  fire: true,
  playSound: true,
  soundId: overrides.profile?.audio?.soundId ?? "my-sound",
  vibrate: false,
  maxVolume: 60,
  startVolume: 10,
  emergencyContacts: [],
  ...overrides,
});

describe("alarm-state", () => {
  beforeEach(() => {
    vi.useFakeTimers();
    vi.spyOn(console, "error").mockImplementation(() => {});
    mocks.read.mockReset();
    mocks.play.mockReset().mockImplementation(() => playback());
    mocks.vibrate.mockReset().mockImplementation(() => playback());
    mocks.stop.mockReset();
  });

  afterEach(() => {
    alarmState.clear();
    alarmState.closeEmergencyContacts();
    vi.useRealTimers();
    vi.restoreAllMocks();
  });

  it("plays the sound and volume of the profile the server picked for an urgent alarm", async () => {
    mocks.read.mockResolvedValue(profile());

    await alarmState.trigger(urgentEvent);

    expect(mocks.read).toHaveBeenCalledWith({ urgency: AlarmUrgency.Urgent });
    expect(mocks.play).toHaveBeenCalledWith("my-sound", {
      urgency: AlarmUrgency.Urgent,
      volume: 60,
      ascending: true,
      startVolume: 10,
      ascendDurationSeconds: 20,
      vibrate: false,
      untilStopped: true,
    });
    expect(alarmState.getActiveAlarm()?.profile?.id).toBe("night-low");
  });

  it("plays the volumes the server served and vibrates only when it says so", async () => {
    mocks.read.mockResolvedValue(answer({ maxVolume: 30, startVolume: 5, vibrate: true }));

    await alarmState.trigger(urgentEvent);

    expect(mocks.play).toHaveBeenCalledWith(
      "my-sound",
      expect.objectContaining({ volume: 30, startVolume: 5, vibrate: true })
    );
  });

  it("does not vibrate when the server says no, whatever the profile stores", async () => {
    mocks.read.mockResolvedValue(
      answer({
        profile: profile({ vibration: { enabled: true } }),
        vibrate: false,
      })
    );

    await alarmState.trigger(urgentEvent);

    expect(mocks.play).toHaveBeenCalledWith(
      "my-sound",
      expect.objectContaining({ vibrate: false })
    );
  });

  it("asks for the warning profile on a warn alarm", async () => {
    mocks.read.mockResolvedValue(profile());

    await alarmState.trigger({ level: "warn", title: "Low" });

    expect(mocks.read).toHaveBeenCalledWith({ urgency: AlarmUrgency.Warning });
  });

  it("plays a warn alarm's sound as a warning", async () => {
    mocks.read.mockResolvedValue(profile());

    await alarmState.trigger({ level: "warn", title: "Low" });

    expect(mocks.play).toHaveBeenCalledWith(
      "my-sound",
      expect.objectContaining({ urgency: AlarmUrgency.Warning, untilStopped: false })
    );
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

  it("still sounds the urgency's default sound at full volume when the read fails", async () => {
    mocks.read.mockRejectedValue(new Error("offline"));

    await alarmState.trigger(urgentEvent);

    expect(mocks.play).toHaveBeenCalledWith(null, {
      urgency: AlarmUrgency.Urgent,
      volume: 100,
      untilStopped: true,
    });
    expect(alarmState.getActiveAlarm()?.event).toEqual(urgentEvent);
    expect(console.error).toHaveBeenCalled();
  });

  it("sounds the urgency's default sound when the read does not answer within the deadline", async () => {
    mocks.read.mockReturnValue(new Promise(() => {}));

    const pending = alarmState.trigger(urgentEvent);
    await vi.advanceTimersByTimeAsync(4999);
    expect(mocks.play).not.toHaveBeenCalled();
    await vi.advanceTimersByTimeAsync(1);
    await pending;

    expect(mocks.play).toHaveBeenCalledTimes(1);
    expect(mocks.play).toHaveBeenCalledWith(null, {
      urgency: AlarmUrgency.Urgent,
      volume: 100,
      untilStopped: true,
    });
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
      urgency: AlarmUrgency.Urgent,
      volume: 60,
      ascending: true,
      startVolume: 10,
      ascendDurationSeconds: 20,
      vibrate: false,
      untilStopped: true,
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
      urgency: AlarmUrgency.Urgent,
      volume: 60,
      ascending: true,
      startVolume: 10,
      ascendDurationSeconds: 20,
      vibrate: false,
      untilStopped: true,
    });
  });

  it("sounds a carried profile with no audio or vibration settings on a failed re-read", async () => {
    mocks.read.mockResolvedValueOnce(answer({ profile: { id: "bare", name: "Bare" } }));
    await alarmState.trigger(urgentEvent);
    mocks.play.mockClear();
    mocks.read.mockRejectedValue(new Error("offline"));

    await alarmState.trigger(urgentEvent);

    expect(mocks.play).toHaveBeenCalledTimes(1);
    expect(mocks.play).toHaveBeenCalledWith(null, {
      urgency: AlarmUrgency.Urgent,
      volume: undefined,
      ascending: undefined,
      startVolume: undefined,
      ascendDurationSeconds: undefined,
      vibrate: undefined,
      untilStopped: true,
    });
  });

  it("does not throw when the sound cannot be played", async () => {
    mocks.read.mockResolvedValue(profile());
    mocks.play.mockImplementation(() => playback(Promise.reject(new Error("audio context"))));

    await expect(alarmState.trigger(urgentEvent)).resolves.toBeUndefined();

    expect(console.error).toHaveBeenCalledWith(
      "The alarm sound could not be played",
      expect.any(Error)
    );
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

  it("shows the first alarm after a page load before its answer arrives", async () => {
    vi.resetModules();
    const fresh = await import("./alarm-state.svelte");
    let arrive: (a: EffectiveAlarm) => void = () => {};
    mocks.read.mockReturnValueOnce(new Promise((resolve) => (arrive = resolve)));

    const pending = fresh.trigger(urgentEvent);

    expect(fresh.getActiveAlarm()?.event).toEqual(urgentEvent);
    arrive(answer());
    await pending;
    fresh.clear();
  });

  describe("a snooze", () => {
    it("lets an urgent alarm break through a warning's snooze, with the urgent profile's sound", async () => {
      mocks.read.mockResolvedValueOnce(profile({ id: "warning" }));
      await alarmState.trigger(warnEvent);
      alarmState.dismiss();
      mocks.play.mockClear();
      mocks.read.mockResolvedValueOnce(
        profile({
          id: "urgent",
          audio: { enabled: true, soundId: "urgent-sound" },
        })
      );

      await alarmState.trigger(urgentEvent);

      expect(alarmState.getActiveAlarm()?.event).toEqual(urgentEvent);
      expect(alarmState.getActiveAlarm()?.profile?.id).toBe("urgent");
      expect(mocks.play).toHaveBeenCalledTimes(1);
      expect(mocks.play.mock.calls[0][0]).toBe("urgent-sound");
      expect(alarmState.getIsSnoozed()).toBe(false);
    });

    it("of an urgent alarm holds a warning", async () => {
      mocks.read.mockResolvedValue(profile());
      await alarmState.trigger(urgentEvent);
      alarmState.dismiss();
      mocks.read.mockClear();
      mocks.play.mockClear();

      await alarmState.trigger(warnEvent);

      expect(mocks.read).not.toHaveBeenCalled();
      expect(mocks.play).not.toHaveBeenCalled();
      expect(alarmState.getActiveAlarm()).toBeNull();
      expect(alarmState.getIsSnoozed()).toBe(true);
    });

    it("of a warning holds another warning", async () => {
      mocks.read.mockResolvedValue(profile());
      await alarmState.trigger(warnEvent);
      alarmState.dismiss();
      mocks.read.mockClear();

      await alarmState.trigger(warnEvent);

      expect(mocks.read).not.toHaveBeenCalled();
      expect(alarmState.getActiveAlarm()).toBeNull();
    });

    describe("that held an alarm", () => {
      const snoozeUrgent = async () => {
        mocks.read.mockResolvedValueOnce(answer());
        await alarmState.trigger(urgentEvent);
        alarmState.snooze(10);
        mocks.play.mockClear();
      };

      it("shows the held warning, with its effective read, when the snooze ends", async () => {
        await snoozeUrgent();
        await alarmState.trigger(warnEvent);
        mocks.read.mockResolvedValueOnce(answer({ profile: profile({ id: "warning" }) }));

        await vi.advanceTimersByTimeAsync(10 * 60 * 1000);

        expect(mocks.read).toHaveBeenLastCalledWith({
          urgency: AlarmUrgency.Warning,
        });
        expect(alarmState.getActiveAlarm()?.event).toEqual(warnEvent);
        expect(alarmState.getActiveAlarm()?.profile?.id).toBe("warning");
        expect(mocks.play).toHaveBeenCalledTimes(1);
        expect(alarmState.getIsSnoozed()).toBe(false);
      });

      it("shows nothing when the alarm was cleared before the snooze ended", async () => {
        await snoozeUrgent();
        await alarmState.trigger(warnEvent);
        alarmState.clear();
        mocks.read.mockClear();

        await vi.advanceTimersByTimeAsync(10 * 60 * 1000);

        expect(mocks.read).not.toHaveBeenCalled();
        expect(alarmState.getActiveAlarm()).toBeNull();
      });

      it("shows a held urgent alarm when an urgent snooze ends", async () => {
        await snoozeUrgent();
        await alarmState.trigger(urgentEvent);
        expect(alarmState.getActiveAlarm()).toBeNull();
        mocks.read.mockResolvedValueOnce(answer());

        await vi.advanceTimersByTimeAsync(10 * 60 * 1000);

        expect(alarmState.getActiveAlarm()?.event).toEqual(urgentEvent);
      });

      it("keeps the held urgent alarm over a warning held after it", async () => {
        mocks.read.mockResolvedValueOnce(answer());
        await alarmState.trigger(urgentEvent);
        alarmState.snooze(10);
        await alarmState.trigger(urgentEvent);
        await alarmState.trigger(warnEvent);
        mocks.read.mockResolvedValueOnce(answer());

        await vi.advanceTimersByTimeAsync(10 * 60 * 1000);

        expect(alarmState.getActiveAlarm()?.event).toEqual(urgentEvent);
      });

      it("does not replace an urgent alarm that broke through with the older held warning", async () => {
        mocks.read.mockResolvedValueOnce(answer());
        await alarmState.trigger(warnEvent);
        alarmState.snooze(10);
        await alarmState.trigger(warnEvent);
        mocks.read.mockResolvedValueOnce(answer({ profile: profile({ id: "urgent" }) }));
        await alarmState.trigger(urgentEvent);
        mocks.read.mockClear();

        await vi.advanceTimersByTimeAsync(10 * 60 * 1000);

        expect(mocks.read).not.toHaveBeenCalled();
        expect(alarmState.getActiveAlarm()?.event).toEqual(urgentEvent);
        expect(alarmState.getActiveAlarm()?.profile?.id).toBe("urgent");
      });

      it("shows the latest of several held alarms of one urgency", async () => {
        await snoozeUrgent();
        await alarmState.trigger({ level: "warn", title: "First" });
        await alarmState.trigger({ level: "warn", title: "Second" });
        mocks.read.mockResolvedValueOnce(answer());

        await vi.advanceTimersByTimeAsync(10 * 60 * 1000);

        expect(alarmState.getActiveAlarm()?.event.title).toBe("Second");
      });

      it("waits for the new snooze to end when it is snoozed again", async () => {
        mocks.read.mockResolvedValueOnce(answer());
        await alarmState.trigger(urgentEvent);
        alarmState.snooze(5);
        await alarmState.trigger(warnEvent);
        alarmState.snooze(10);
        mocks.read.mockResolvedValue(answer());

        await vi.advanceTimersByTimeAsync(5 * 60 * 1000);
        expect(alarmState.getActiveAlarm()).toBeNull();
        await vi.advanceTimersByTimeAsync(5 * 60 * 1000);

        expect(alarmState.getActiveAlarm()?.event).toEqual(warnEvent);
      });

      it("shows a held urgent alarm, not a later warning, when the snooze time has passed but its timer has not fired", async () => {
        await snoozeUrgent();
        await alarmState.trigger(urgentEvent);
        vi.setSystemTime(Date.now() + 10 * 60 * 1000 + 1);
        mocks.read.mockResolvedValue(answer());

        await alarmState.trigger(warnEvent);

        expect(alarmState.getActiveAlarm()?.event).toEqual(urgentEvent);
        mocks.read.mockClear();
        await vi.advanceTimersByTimeAsync(10 * 60 * 1000);
        expect(mocks.read).not.toHaveBeenCalled();
        expect(alarmState.getActiveAlarm()?.event).toEqual(urgentEvent);
      });

      it("forgets a held warning when a warning shows after the snooze time has passed", async () => {
        mocks.read.mockResolvedValue(answer());
        await alarmState.trigger(warnEvent);
        alarmState.snooze(10);
        await alarmState.trigger({ level: "warn", title: "Held" });
        vi.setSystemTime(Date.now() + 10 * 60 * 1000 + 1);
        await alarmState.trigger({ level: "warn", title: "Shown" });
        expect(alarmState.getActiveAlarm()?.event.title).toBe("Shown");
        alarmState.snooze(5);

        await vi.advanceTimersByTimeAsync(5 * 60 * 1000);

        expect(alarmState.getActiveAlarm()).toBeNull();
      });

      it("shows nothing when an urgent alarm that broke through is snoozed and the old held warning is forgotten", async () => {
        mocks.read.mockResolvedValue(answer());
        await alarmState.trigger(warnEvent);
        alarmState.snooze(10);
        await alarmState.trigger(warnEvent);
        await alarmState.trigger(urgentEvent);
        alarmState.snooze(5);
        mocks.read.mockClear();

        await vi.advanceTimersByTimeAsync(5 * 60 * 1000);

        expect(mocks.read).not.toHaveBeenCalled();
        expect(alarmState.getActiveAlarm()).toBeNull();
      });

      it("keeps the held alarm when it is snoozed again", async () => {
        await snoozeUrgent();
        await alarmState.trigger(warnEvent);
        await vi.advanceTimersByTimeAsync(5 * 60 * 1000);
        alarmState.snooze(10);
        mocks.read.mockResolvedValueOnce(answer());

        await vi.advanceTimersByTimeAsync(10 * 60 * 1000);

        expect(alarmState.getActiveAlarm()?.event).toEqual(warnEvent);
      });
    });
  });

  describe("follows the server's answer", () => {
    it("shows nothing and plays nothing when alarms are switched off", async () => {
      mocks.read.mockResolvedValue(answer({ fire: false }));

      await alarmState.trigger(urgentEvent);

      expect(alarmState.getActiveAlarm()).toBeNull();
      expect(mocks.play).not.toHaveBeenCalled();
    });

    it("silences an alarm already sounding when the next answer says alarms are off", async () => {
      mocks.read.mockResolvedValueOnce(
        answer({
          profile: profile({
            visual: { screenFlash: true, flashIntervalMs: 500 },
          }),
        })
      );
      await alarmState.trigger(urgentEvent);
      vi.advanceTimersByTime(500);
      const sounding = lastPlayback();
      mocks.read.mockResolvedValueOnce(answer({ fire: false }));

      await alarmState.trigger(urgentEvent);

      expect(sounding.stop).toHaveBeenCalled();
      expect(mocks.stop).not.toHaveBeenCalled();
      expect(alarmState.getIsFlashing()).toBe(false);
      expect(alarmState.getActiveAlarm()).toBeNull();
    });

    it("leaves another caller's urgent sound playing when alarms were switched off", async () => {
      mocks.play.mockReturnValueOnce(null);
      mocks.read.mockResolvedValueOnce(answer());
      await alarmState.trigger(warnEvent);
      mocks.read.mockResolvedValueOnce(answer({ fire: false }));

      await alarmState.trigger(warnEvent);

      expect(mocks.stop).not.toHaveBeenCalled();
      expect(alarmState.getActiveAlarm()).toBeNull();
    });

    it("does not show the next alarm before its answer once alarms were switched off", async () => {
      mocks.read.mockResolvedValueOnce(answer({ fire: false }));
      await alarmState.trigger(urgentEvent);
      let arrive: (a: EffectiveAlarm) => void = () => {};
      mocks.read.mockReturnValueOnce(new Promise((resolve) => (arrive = resolve)));

      const pending = alarmState.trigger(urgentEvent);
      expect(alarmState.getActiveAlarm()).toBeNull();

      arrive(answer());
      await pending;

      expect(alarmState.getActiveAlarm()?.event).toEqual(urgentEvent);
      expect(mocks.play).toHaveBeenCalledTimes(1);
    });

    it("still shows and sounds the alarm when the read fails after alarms were switched off", async () => {
      mocks.read.mockResolvedValueOnce(answer({ fire: false }));
      await alarmState.trigger(urgentEvent);
      mocks.read.mockRejectedValueOnce(new Error("offline"));

      await alarmState.trigger(urgentEvent);

      expect(alarmState.getActiveAlarm()?.event).toEqual(urgentEvent);
      expect(mocks.play).toHaveBeenCalledWith(null, {
        urgency: AlarmUrgency.Urgent,
        volume: 100,
        untilStopped: true,
      });
    });

    it("puts an alarm up that neither sounds nor vibrates once alarms were switched off", async () => {
      mocks.read.mockResolvedValueOnce(answer({ fire: false }));
      await alarmState.trigger(urgentEvent);
      mocks.read.mockResolvedValueOnce(answer({ playSound: false, vibrate: false }));

      await alarmState.trigger(urgentEvent);

      const screenAlarm = channel.tracked.alarms[0];
      expect(screenAlarm.up).toBe(true);
      expect(screenAlarm.urgency).toBe(AlarmUrgency.Urgent);
      expect(mocks.play).not.toHaveBeenCalled();
    });

    it("shows and sounds the alarm when the answer leaves out whether alarms are on", async () => {
      mocks.read.mockResolvedValue(answer({ fire: undefined, playSound: undefined }));

      await alarmState.trigger(urgentEvent);

      expect(alarmState.getActiveAlarm()?.event).toEqual(urgentEvent);
      expect(mocks.play).toHaveBeenCalledOnce();
    });

    it("shows and flashes the alarm without its sound when the answer mutes it", async () => {
      mocks.read.mockResolvedValue(
        answer({
          playSound: false,
          profile: profile({
            visual: { screenFlash: true, flashIntervalMs: 500 },
          }),
        })
      );

      await alarmState.trigger(urgentEvent);
      vi.advanceTimersByTime(500);

      expect(alarmState.getActiveAlarm()?.profile?.id).toBe("night-low");
      expect(alarmState.getIsFlashing()).toBe(true);
      expect(mocks.play).not.toHaveBeenCalled();
    });

    it("plays the sound the server served over the one the stored profile names", async () => {
      mocks.read.mockResolvedValue(answer({ soundId: "served-sound" }));

      await alarmState.trigger(urgentEvent);

      expect(mocks.play.mock.calls[0][0]).toBe("served-sound");
    });

    it("vibrates the served pattern without the sound when the answer mutes the sound and asks to vibrate", async () => {
      mocks.read.mockResolvedValue(
        answer({
          playSound: false,
          vibrate: true,
          vibrationPattern: [300, 100],
        })
      );

      await alarmState.trigger(urgentEvent);

      expect(mocks.vibrate).toHaveBeenCalledWith({
        urgency: AlarmUrgency.Urgent,
        vibrationPattern: [300, 100],
      });
      expect(mocks.play).not.toHaveBeenCalled();
      expect(mocks.stop).not.toHaveBeenCalled();
    });

    it("keeps the handle of its vibration, so a clear stops it", async () => {
      mocks.read.mockResolvedValue(answer({ playSound: false, vibrate: true }));
      await alarmState.trigger(urgentEvent);

      alarmState.clear();

      expect(lastPlayback(mocks.vibrate).stop).toHaveBeenCalled();
    });

    it("ends its own earlier sound up to the alarm's urgency when a vibration cannot start", async () => {
      mocks.read.mockResolvedValueOnce(answer());
      await alarmState.trigger(urgentEvent);
      const sounding = lastPlayback();
      mocks.vibrate.mockReturnValueOnce(null);
      mocks.read.mockResolvedValueOnce(answer({ playSound: false, vibrate: true }));

      await alarmState.trigger(urgentEvent);

      expect(sounding.stopUpTo).toHaveBeenCalledWith(AlarmUrgency.Urgent);
    });

    it("neither plays nor vibrates when the answer has neither, and ends its own earlier sound up to the alarm's urgency", async () => {
      mocks.read.mockResolvedValueOnce(answer());
      await alarmState.trigger(urgentEvent);
      const sounding = lastPlayback();
      mocks.play.mockClear();
      mocks.read.mockResolvedValueOnce(answer({ playSound: false, vibrate: false }));

      await alarmState.trigger(urgentEvent);

      expect(mocks.vibrate).not.toHaveBeenCalled();
      expect(mocks.play).not.toHaveBeenCalled();
      expect(sounding.stopUpTo).toHaveBeenCalledWith(AlarmUrgency.Urgent);
      expect(mocks.stop).not.toHaveBeenCalled();
    });

    it("logs a vibration that fails and still shows the alarm", async () => {
      mocks.vibrate.mockImplementation(() => playback(Promise.reject(new Error("no vibration"))));
      mocks.read.mockResolvedValue(answer({ playSound: false, vibrate: true }));

      await alarmState.trigger(urgentEvent);

      expect(console.error).toHaveBeenCalledWith("The alarm could not vibrate", expect.any(Error));
      expect(alarmState.getActiveAlarm()?.event).toEqual(urgentEvent);
    });

    it("vibrates the served pattern with the sound, and again on a failed re-read", async () => {
      mocks.read.mockResolvedValueOnce(
        answer({ vibrate: true, vibrationPattern: [600, 200, 600] })
      );
      await alarmState.trigger(urgentEvent);
      mocks.read.mockRejectedValueOnce(new Error("offline"));

      await alarmState.trigger(urgentEvent);

      expect(mocks.play).toHaveBeenCalledTimes(2);
      for (const [, options] of mocks.play.mock.calls)
        expect(options).toMatchObject({ vibrationPattern: [600, 200, 600] });
    });

    it("gives no pattern when no answer served one, so the player vibrates its own", async () => {
      mocks.read.mockRejectedValueOnce(new Error("offline"));

      await alarmState.trigger(urgentEvent);

      expect(mocks.play.mock.calls[0][1].vibrationPattern).toBeUndefined();
    });

    it("ends its own warning sound up to a warning when the next warning answer mutes it", async () => {
      mocks.read.mockResolvedValueOnce(answer());
      await alarmState.trigger(warnEvent);
      const warning = lastPlayback();
      mocks.read.mockResolvedValueOnce(answer({ playSound: false }));

      await alarmState.trigger(warnEvent);

      expect(warning.stopUpTo).toHaveBeenCalledWith(AlarmUrgency.Warning);
      expect(mocks.stop).not.toHaveBeenCalled();
    });

    it("plays the sound when the answer says to, even for a profile whose own audio is off", async () => {
      mocks.read.mockResolvedValue(
        answer({
          profile: profile({ audio: { enabled: false, soundId: "my-sound" } }),
        })
      );

      await alarmState.trigger(urgentEvent);

      expect(mocks.play).toHaveBeenCalledTimes(1);
      expect(mocks.play.mock.calls[0][0]).toBe("my-sound");
    });

    it("sounds the carried profile on a failed re-read even when its own audio is off", async () => {
      mocks.read.mockResolvedValueOnce(
        answer({
          profile: profile({ audio: { enabled: false, soundId: "my-sound" } }),
        })
      );
      await alarmState.trigger(urgentEvent);
      mocks.read.mockRejectedValueOnce(new Error("offline"));

      await alarmState.trigger(urgentEvent);

      expect(mocks.play).toHaveBeenCalledTimes(2);
      expect(mocks.play.mock.calls[1][0]).toBe("my-sound");
    });

    it("restarts the carried profile's flash when the re-read fails", async () => {
      mocks.read.mockResolvedValueOnce(
        answer({
          profile: profile({
            visual: { screenFlash: true, flashIntervalMs: 500 },
          }),
        })
      );
      await alarmState.trigger(urgentEvent);
      vi.advanceTimersByTime(500);
      mocks.read.mockRejectedValueOnce(new Error("offline"));

      await alarmState.trigger(urgentEvent);

      expect(alarmState.getIsFlashing()).toBe(false);
      vi.advanceTimersByTime(500);
      expect(alarmState.getIsFlashing()).toBe(true);
    });

    it("plays the sound the server served for a profile with no audio or vibration settings", async () => {
      mocks.read.mockResolvedValue(
        answer({ profile: { id: "bare", name: "Bare" }, soundId: "alarm-urgent" })
      );

      await alarmState.trigger(urgentEvent);

      expect(mocks.play).toHaveBeenCalledWith("alarm-urgent", {
        urgency: AlarmUrgency.Urgent,
        volume: 60,
        ascending: undefined,
        startVolume: 10,
        ascendDurationSeconds: undefined,
        vibrate: false,
        untilStopped: true,
      });
    });
  });

  describe("emergency contacts", () => {
    const jane = { id: "jane", name: "Jane", phone: "+1 555-0123" };

    it("carries the contacts the server offers", async () => {
      mocks.read.mockResolvedValue(answer({ emergencyContacts: [jane] }));

      await alarmState.trigger(urgentEvent);

      expect(alarmState.getActiveAlarm()?.emergencyContacts).toEqual([jane]);
    });

    it("keeps the contacts when the re-read of a continuing alarm fails", async () => {
      mocks.read.mockResolvedValueOnce(answer({ emergencyContacts: [jane] }));
      await alarmState.trigger(urgentEvent);
      mocks.read.mockRejectedValueOnce(new Error("offline"));

      await alarmState.trigger(urgentEvent);

      expect(alarmState.getActiveAlarm()?.emergencyContacts).toEqual([jane]);
    });

    it("offers no contacts when a failed read has no alarm of the urgency to carry them from", async () => {
      mocks.read.mockResolvedValueOnce(answer({ emergencyContacts: [jane] }));
      await alarmState.trigger(warnEvent);
      mocks.read.mockRejectedValueOnce(new Error("offline"));

      await alarmState.trigger(urgentEvent);

      expect(alarmState.getActiveAlarm()?.emergencyContacts).toEqual([]);
    });

    it("does nothing when no alarm with a profile is on screen", () => {
      alarmState.showEmergencyContacts();

      expect(alarmState.getEmergencyView()).toBeNull();
      expect(alarmState.getIsSnoozed()).toBe(false);
    });

    it("stops the sound and shows the contacts until they are closed", async () => {
      mocks.read.mockResolvedValue(answer({ emergencyContacts: [jane] }));
      await alarmState.trigger(urgentEvent);
      mocks.stop.mockClear();

      alarmState.showEmergencyContacts();

      expect(mocks.stop).toHaveBeenCalled();
      expect(alarmState.getActiveAlarm()).toBeNull();
      expect(alarmState.getEmergencyView()).toEqual({
        profile: profile(),
        contacts: [jane],
      });

      vi.advanceTimersByTime(60 * 60_000);
      expect(alarmState.getEmergencyView()).not.toBeNull();

      alarmState.closeEmergencyContacts();
      expect(alarmState.getEmergencyView()).toBeNull();
    });

    it("stays open when the alarm is cleared from elsewhere", async () => {
      mocks.read.mockResolvedValue(answer({ emergencyContacts: [jane] }));
      await alarmState.trigger(urgentEvent);
      alarmState.showEmergencyContacts();

      alarmState.clear();

      expect(alarmState.getEmergencyView()?.contacts).toEqual([jane]);
      alarmState.closeEmergencyContacts();
      expect(alarmState.getEmergencyView()).toBeNull();
    });

    it("snoozes the alarm, as dismiss does", async () => {
      mocks.read.mockResolvedValue(answer({ emergencyContacts: [jane] }));
      await alarmState.trigger(urgentEvent);

      alarmState.showEmergencyContacts();

      vi.advanceTimersByTime(7 * 60_000 - 1);
      expect(alarmState.getIsSnoozed()).toBe(true);
      vi.advanceTimersByTime(1);
      expect(alarmState.getIsSnoozed()).toBe(false);
    });

    it("closes when a new alarm arrives", async () => {
      mocks.read.mockResolvedValueOnce(answer({ emergencyContacts: [jane] }));
      await alarmState.trigger(warnEvent);
      alarmState.showEmergencyContacts();
      mocks.read.mockResolvedValueOnce(answer());

      await alarmState.trigger(urgentEvent);

      expect(alarmState.getEmergencyView()).toBeNull();
      expect(alarmState.getActiveAlarm()?.event).toEqual(urgentEvent);
    });

    it("stays open while a held alarm arrives", async () => {
      mocks.read.mockResolvedValueOnce(answer({ emergencyContacts: [jane] }));
      await alarmState.trigger(urgentEvent);
      alarmState.showEmergencyContacts();

      await alarmState.trigger(warnEvent);

      expect(alarmState.getEmergencyView()).not.toBeNull();
    });
  });

  describe("while the profile is being read", () => {
    const held = () => {
      let arrive: (p: AlarmProfileConfiguration) => void = () => {};
      const read = new Promise<AlarmProfileConfiguration>((resolve) => (arrive = resolve));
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
      await alarmState.trigger(warnEvent);
      const second = held();
      mocks.read.mockReturnValueOnce(second.read);

      const pending = alarmState.trigger(urgentEvent);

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
      mocks.read.mockReturnValueOnce(first.read).mockReturnValueOnce(second.read);
      const a = alarmState.trigger({ level: "warn", title: "Low" });
      const b = alarmState.trigger(urgentEvent);

      second.arrive(profile({ id: "urgent", audio: { enabled: true, soundId: "b-sound" } }));
      await b;
      first.arrive(profile({ id: "warning", audio: { enabled: true, soundId: "a-sound" } }));
      await a;

      expect(alarmState.getActiveAlarm()?.profile?.id).toBe("urgent");
      expect(alarmState.getActiveAlarm()?.event.level).toBe("urgent");
      expect(mocks.play).toHaveBeenCalledTimes(1);
      expect(mocks.play.mock.calls[0][0]).toBe("b-sound");
    });
  });

  it("reads the bridge level as an urgency", () => {
    expect(alarmState.urgencyOf({ level: "urgent" })).toBe(AlarmUrgency.Urgent);
    expect(alarmState.urgencyOf({ level: "warn" })).toBe(AlarmUrgency.Warning);
    expect(alarmState.urgencyOf({ level: "warning" })).toBe(AlarmUrgency.Warning);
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

  it("says whether there was an alarm to clear", async () => {
    mocks.read.mockResolvedValue(profile());
    expect(alarmState.clear()).toBe(false);

    await alarmState.trigger(warnEvent);
    expect(alarmState.clear()).toBe(true);
    expect(alarmState.clear()).toBe(false);

    await alarmState.trigger(urgentEvent);
    alarmState.dismiss();
    expect(alarmState.clear()).toBe(true);
  });

  it("stops the sound it started when it clears", async () => {
    mocks.read.mockResolvedValue(profile());
    await alarmState.trigger(warnEvent);

    alarmState.clear();

    expect(lastPlayback().stop).toHaveBeenCalled();
    expect(mocks.stop).not.toHaveBeenCalled();
  });

  it("leaves another caller's urgent sound playing when it clears a warning that sound outranked", async () => {
    mocks.play.mockReturnValueOnce(null);
    mocks.read.mockResolvedValue(profile());
    await alarmState.trigger(warnEvent);

    alarmState.clear();

    expect(mocks.stop).not.toHaveBeenCalled();
  });

  it("stops its own urgent sound when it clears with a warning in the banner", async () => {
    mocks.read.mockResolvedValue(profile());
    await alarmState.trigger(urgentEvent);
    const urgent = lastPlayback();
    mocks.play.mockReturnValueOnce(null);
    await alarmState.trigger(warnEvent);

    alarmState.clear();

    expect(urgent.stop).toHaveBeenCalled();
    expect(mocks.stop).not.toHaveBeenCalled();
  });

  it("stops no sound when it clears with no alarm showing", async () => {
    mocks.read.mockResolvedValue(profile());
    await alarmState.trigger(urgentEvent);
    alarmState.dismiss();
    const dismissed = lastPlayback();
    mocks.stop.mockClear();

    alarmState.clear();

    expect(mocks.stop).not.toHaveBeenCalled();
    expect(dismissed.stop).not.toHaveBeenCalled();
  });

  it("clears the alarm and any snooze, and drops a profile still being read", async () => {
    mocks.read.mockResolvedValue(profile());
    await alarmState.trigger(urgentEvent);
    alarmState.dismiss();
    expect(alarmState.getIsSnoozed()).toBe(true);

    alarmState.clear();

    expect(alarmState.getIsSnoozed()).toBe(false);
    expect(alarmState.getActiveAlarm()).toBeNull();

    let arrive: (p: AlarmProfileConfiguration) => void = () => {};
    mocks.read.mockReturnValueOnce(new Promise((resolve) => (arrive = resolve)));
    mocks.play.mockClear();
    const pending = alarmState.trigger(urgentEvent);
    alarmState.clear();
    arrive(profile());
    await pending;
    expect(mocks.play).not.toHaveBeenCalled();
    expect(alarmState.getActiveAlarm()).toBeNull();
  });

  it("vibrates when the profile asks, and leaves a missing sound id to the player's default", async () => {
    mocks.read.mockResolvedValue(
      profile({
        audio: { enabled: true, maxVolume: 40 },
        vibration: { enabled: true },
      })
    );

    await alarmState.trigger(urgentEvent);

    expect(mocks.play).toHaveBeenCalledWith(
      null,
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
      mocks.play.mockReturnValue(playback(new Promise(() => {})));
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

    it("never toggles faster than every 200 ms, whatever the profile asks", async () => {
      mocks.read.mockResolvedValue(profile({ visual: { screenFlash: true, flashIntervalMs: 50 } }));
      await alarmState.trigger(urgentEvent);

      vi.advanceTimersByTime(199);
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
  describe("with a more urgent alarm up", () => {
    /** The alarms alarm-state tracks, in the order it made them at import. */
    const screenAlarm = () => channel.tracked.alarms[0];
    const bannerAlarm = () => channel.tracked.alarms[1];
    const others: { lower(): void }[] = [];

    /** An urgent alarm another surface, such as the critical alert takeover, has up. */
    const otherSurface = () => {
      const alarm = channel.tracked.trackAlarm();
      others.push(alarm);
      alarm.show(AlarmUrgency.Urgent);
      return alarm;
    };

    afterEach(() => {
      for (const alarm of others.splice(0)) alarm.lower();
    });

    it("shows a warning under an urgent alarm as the banner, plays nothing and keeps the urgent alarm on screen", async () => {
      mocks.read.mockResolvedValueOnce(answer());
      await alarmState.trigger(urgentEvent);
      const urgent = lastPlayback();
      mocks.read.mockClear();

      await alarmState.trigger(warnEvent);

      expect(alarmState.getBanner()).toEqual(warnEvent);
      expect(alarmState.getActiveAlarm()?.event).toEqual(urgentEvent);
      expect(alarmState.getActiveAlarm()?.profile?.id).toBe("night-low");
      expect(mocks.read).not.toHaveBeenCalled();
      expect(mocks.play).toHaveBeenCalledTimes(1);
      expect(mocks.vibrate).not.toHaveBeenCalled();
      expect(urgent.stop).not.toHaveBeenCalled();
      expect(urgent.stopUpTo).not.toHaveBeenCalled();
      expect(bannerAlarm().waiting).toBe(true);
    });

    it("shows a warning under another surface's urgent alarm as the banner and puts nothing on screen", async () => {
      otherSurface();

      await alarmState.trigger(warnEvent);

      expect(alarmState.getBanner()).toEqual(warnEvent);
      expect(alarmState.getActiveAlarm()).toBeNull();
      expect(mocks.read).not.toHaveBeenCalled();
      expect(mocks.play).not.toHaveBeenCalled();
    });

    it("shows the urgent alarm on screen while its profile is read, so a warning then goes to the banner", async () => {
      mocks.read.mockReturnValueOnce(new Promise(() => {}));
      void alarmState.trigger(urgentEvent);

      await alarmState.trigger(warnEvent);

      expect(alarmState.getBanner()).toEqual(warnEvent);
      expect(alarmState.getActiveAlarm()?.event).toEqual(urgentEvent);
    });

    it("replaces the banner's alarm with a newer less urgent one", async () => {
      otherSurface();
      const newer = { level: "warn", title: "High" };

      await alarmState.trigger(warnEvent);
      await alarmState.trigger(newer);

      expect(alarmState.getBanner()).toEqual(newer);
    });

    it("lets an alarm of the same urgency take the screen as before", async () => {
      otherSurface();
      mocks.read.mockResolvedValueOnce(answer());

      await alarmState.trigger(urgentEvent);

      expect(alarmState.getActiveAlarm()?.event).toEqual(urgentEvent);
      expect(alarmState.getBanner()).toBeNull();
      expect(mocks.play).toHaveBeenCalledTimes(1);
    });

    it("dismisses only the banner's alarm from the banner", async () => {
      mocks.read.mockResolvedValueOnce(answer());
      await alarmState.trigger(urgentEvent);
      const urgent = lastPlayback();
      await alarmState.trigger(warnEvent);

      alarmState.dismissBanner();

      expect(alarmState.getBanner()).toBeNull();
      expect(bannerAlarm().up).toBe(false);
      expect(alarmState.getActiveAlarm()?.event).toEqual(urgentEvent);
      expect(alarmState.getIsSnoozed()).toBe(false);
      expect(mocks.stop).not.toHaveBeenCalled();
      expect(urgent.stop).not.toHaveBeenCalled();
    });

    it.each([
      ["dismissed", () => alarmState.dismiss()],
      ["snoozed", () => alarmState.snooze(10)],
      ["closed for its emergency contacts", () => alarmState.showEmergencyContacts()],
    ])(
      "stops every playback, then lowers the urgent alarm when it is %s",
      async (_how, acknowledge) => {
        mocks.read.mockResolvedValueOnce(answer());
        await alarmState.trigger(urgentEvent);
        const lower = vi.spyOn(screenAlarm(), "lower");

        acknowledge();

        expect(screenAlarm().up).toBe(false);
        expect(mocks.stop).toHaveBeenCalledTimes(1);
        expect(mocks.stop.mock.invocationCallOrder[0]).toBeLessThan(
          lower.mock.invocationCallOrder[0]
        );
        lower.mockRestore();
      }
    );

    it("moves the banner's warning to the screen with its own sound when it comes back after the urgent alarm is dismissed", async () => {
      mocks.read.mockResolvedValueOnce(answer());
      await alarmState.trigger(urgentEvent);
      await alarmState.trigger(warnEvent);
      alarmState.dismiss();
      mocks.play.mockClear();
      mocks.read.mockResolvedValueOnce(
        answer({ profile: profile({ id: "low", audio: { enabled: true, soundId: "low-sound" } }) })
      );

      bannerAlarm().comeBack();
      await vi.advanceTimersByTimeAsync(0);

      expect(alarmState.getBanner()).toBeNull();
      expect(bannerAlarm().up).toBe(false);
      expect(alarmState.getActiveAlarm()?.event).toEqual(warnEvent);
      expect(alarmState.getActiveAlarm()?.profile?.id).toBe("low");
      expect(mocks.read).toHaveBeenLastCalledWith({ urgency: AlarmUrgency.Warning });
      expect(mocks.play).toHaveBeenCalledTimes(1);
      expect(mocks.play).toHaveBeenCalledWith(
        "low-sound",
        expect.objectContaining({ urgency: AlarmUrgency.Warning })
      );
    });

    it("keeps the urgent alarm's snooze when the warning that moved to the screen is dismissed", async () => {
      mocks.read.mockResolvedValue(answer());
      await alarmState.trigger(urgentEvent);
      await alarmState.trigger(warnEvent);
      alarmState.snooze(10);
      bannerAlarm().comeBack();
      await vi.advanceTimersByTimeAsync(0);
      expect(alarmState.getActiveAlarm()?.event).toEqual(warnEvent);

      alarmState.dismiss();
      await alarmState.trigger(urgentEvent);
      expect(alarmState.getActiveAlarm()).toBeNull();
      await vi.advanceTimersByTimeAsync(10 * 60_000);

      expect(alarmState.getActiveAlarm()?.event).toEqual(urgentEvent);
    });

    it("plays its sound again from the beginning when its alarm comes back after another surface's alarm went", async () => {
      mocks.read.mockResolvedValueOnce(answer({ vibrate: true, vibrationPattern: [300] }));
      await alarmState.trigger(urgentEvent);
      const [soundId, options] = mocks.play.mock.calls[0];
      mocks.play.mockClear();

      screenAlarm().comeBack();

      expect(mocks.play).toHaveBeenCalledTimes(1);
      expect(mocks.play).toHaveBeenCalledWith(soundId, options);
      expect(options).toMatchObject({ ascending: true, startVolume: 10, vibrationPattern: [300] });
      expect(alarmState.getActiveAlarm()?.event).toEqual(urgentEvent);
    });

    it("stops the sound that came back, not the one it replaced, when the next alarm is silent", async () => {
      mocks.read.mockResolvedValueOnce(answer());
      await alarmState.trigger(urgentEvent);
      const first = lastPlayback();
      screenAlarm().comeBack();
      const again = lastPlayback();
      mocks.read.mockResolvedValueOnce(answer({ playSound: false, vibrate: false }));

      await alarmState.trigger({ ...urgentEvent, title: "Still low" });

      expect(again.stopUpTo).toHaveBeenCalledWith(AlarmUrgency.Urgent);
      expect(first.stopUpTo).not.toHaveBeenCalled();
    });

    it("drops an earlier alarm's wait and sound when the next alarm takes the screen", async () => {
      mocks.play.mockReturnValueOnce(null);
      mocks.read.mockResolvedValueOnce(answer());
      await alarmState.trigger(urgentEvent);
      expect(screenAlarm().waiting).toBe(true);
      let arrive: (a: EffectiveAlarm) => void = () => {};
      mocks.read.mockReturnValueOnce(new Promise((resolve) => (arrive = resolve)));

      const pending = alarmState.trigger({ ...urgentEvent, title: "Still low" });
      expect(screenAlarm().waiting).toBe(false);
      mocks.play.mockClear();
      screenAlarm().comeBack();
      expect(mocks.play).not.toHaveBeenCalled();

      screenAlarm().wait(AlarmUrgency.Urgent);
      arrive(answer({ playSound: false, vibrate: false }));
      await pending;

      expect(screenAlarm().waiting).toBe(false);
      screenAlarm().comeBack();
      expect(mocks.play).not.toHaveBeenCalled();
    });

    it("shows no banner while alarms are switched off", async () => {
      mocks.read.mockResolvedValue(answer({ fire: false }));
      await alarmState.trigger(urgentEvent);
      otherSurface();

      await alarmState.trigger(warnEvent);

      expect(mocks.read).toHaveBeenLastCalledWith({ urgency: AlarmUrgency.Warning });
      expect(alarmState.getBanner()).toBeNull();
      expect(bannerAlarm().up).toBe(false);
    });

    it.each([
      ["says they are on again", () => mocks.read.mockResolvedValueOnce(answer())],
      ["fails", () => mocks.read.mockRejectedValueOnce(new Error("offline"))],
    ])(
      "shows the banner when alarms were switched off and the next read %s",
      async (_how, nextRead) => {
        mocks.read.mockResolvedValueOnce(answer({ fire: false }));
        await alarmState.trigger(urgentEvent);
        otherSurface();
        nextRead();

        await alarmState.trigger(warnEvent);

        expect(alarmState.getBanner()).toEqual(warnEvent);
        expect(bannerAlarm().waiting).toBe(true);
      }
    );

    it("keeps the banner's warning waiting and silent while the emergency contacts are open, and shows it when they close", async () => {
      mocks.read.mockResolvedValueOnce(answer());
      await alarmState.trigger(urgentEvent);
      await alarmState.trigger(warnEvent);
      mocks.play.mockClear();
      const lower = screenAlarm().lower;
      const lowered = vi.spyOn(screenAlarm(), "lower").mockImplementation(() => {
        lower();
        bannerAlarm().comeBack();
      });

      alarmState.showEmergencyContacts();
      await vi.advanceTimersByTimeAsync(0);
      lowered.mockRestore();

      expect(alarmState.getEmergencyView()).not.toBeNull();
      expect(alarmState.getActiveAlarm()).toBeNull();
      expect(bannerAlarm().waiting).toBe(true);
      expect(mocks.play).not.toHaveBeenCalled();

      mocks.read.mockResolvedValueOnce(answer());
      alarmState.closeEmergencyContacts();
      await vi.advanceTimersByTimeAsync(0);

      expect(alarmState.getBanner()).toBeNull();
      expect(bannerAlarm().up).toBe(false);
      expect(alarmState.getActiveAlarm()?.event).toEqual(warnEvent);
      expect(mocks.play).toHaveBeenCalledWith(
        "my-sound",
        expect.objectContaining({ urgency: AlarmUrgency.Warning })
      );
    });

    it("keeps the banner's warning a banner when the emergency contacts close under another surface's urgent alarm", async () => {
      mocks.read.mockResolvedValueOnce(answer());
      await alarmState.trigger(urgentEvent);
      await alarmState.trigger(warnEvent);
      alarmState.showEmergencyContacts();
      otherSurface();

      alarmState.closeEmergencyContacts();

      expect(alarmState.getBanner()).toEqual(warnEvent);
      expect(alarmState.getActiveAlarm()).toBeNull();
    });

    it("drops the banner on a clear", async () => {
      otherSurface();
      await alarmState.trigger(warnEvent);

      alarmState.clear();

      expect(alarmState.getBanner()).toBeNull();
      expect(bannerAlarm().up).toBe(false);
    });

    it("shows a warning on screen once no more urgent alarm is up", async () => {
      const takeover = otherSurface();
      takeover.lower();
      mocks.read.mockResolvedValueOnce(answer());

      await alarmState.trigger(warnEvent);

      expect(alarmState.getBanner()).toBeNull();
      expect(alarmState.getActiveAlarm()?.event).toEqual(warnEvent);
    });
  });
});
