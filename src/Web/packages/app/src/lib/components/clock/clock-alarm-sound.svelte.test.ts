import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { AlarmUrgency, ClockAlarmSound as Sound, type ClockAlertDto } from "@nocturne/api-client";

const stop = vi.hoisted(() => vi.fn());
const audio = vi.hoisted(() => ({
  unlockAlarmAudio: vi.fn(async () => true),
  startAlarmSound: vi.fn(
    (_id: string | null, _options: { urgency: AlarmUrgency }): ReturnType<typeof playback> | null =>
      playback(Promise.resolve())
  ),
  watchAlarmAudio: vi.fn((_onChange: (running: boolean) => void) => () => {}),
}));
const channel = vi.hoisted(() => ({}) as { tracked: ReturnType<typeof fakeTrackedAlarms> });

function playback(done: Promise<void>) {
  return { done, stop, stopUpTo: vi.fn() };
}
vi.mock("#lib/audio/alarm-sounds.js", async () => {
  const { fakeTrackedAlarms } = await import("#lib/test-stubs/tracked-alarms.js");
  channel.tracked = fakeTrackedAlarms((id, options) => audio.startAlarmSound(id, options));
  return {
    ...audio,
    trackAlarm: channel.tracked.trackAlarm,
    isOutrankedByAlarm: channel.tracked.isOutrankedByAlarm,
  };
});

import { ClockAlarmSound, SOUND_ON_KEY } from "./clock-alarm-sound.svelte.js";
import type { fakeTrackedAlarms } from "#lib/test-stubs/tracked-alarms.js";

/** The alarm the clock made last tracks. */
const clockAlarm = () => channel.tracked.alarms.at(-1)!;

const alert = (overrides: Partial<ClockAlertDto> = {}): ClockAlertDto => ({
  id: "a",
  ruleName: "Low",
  sounding: true,
  sound: Sound.Alarm,
  ...overrides,
});

const settle = () => new Promise((resolve) => setTimeout(resolve, 0));
/** The sound each play named, or the default of its urgency for a play that named none. */
const played = () =>
  audio.startAlarmSound.mock.calls.map(([id, options]) => id ?? `default ${options.urgency}`);
const WARNING_DEFAULT = `default ${AlarmUrgency.Warning}`;
const URGENT_DEFAULT = `default ${AlarmUrgency.Urgent}`;

/** A play that lasts until its own handle stops it, as a real alarm tone does. */
function playUntilStopped() {
  let end: (() => void) | null = null;
  audio.startAlarmSound.mockImplementation((id: string | null) =>
    playback(id === "chime" ? Promise.resolve() : new Promise<void>((resolve) => (end = resolve)))
  );
  stop.mockImplementation(() => end?.());
}

describe("ClockAlarmSound", () => {
  let sound: ClockAlarmSound;

  beforeEach(() => {
    localStorage.removeItem(SOUND_ON_KEY);
    audio.unlockAlarmAudio.mockReset();
    audio.unlockAlarmAudio.mockResolvedValue(true);
    audio.startAlarmSound.mockReset();
    audio.startAlarmSound.mockImplementation(() => playback(Promise.resolve()));
    stop.mockReset();
    audio.watchAlarmAudio.mockReset();
    audio.watchAlarmAudio.mockReturnValue(() => {});
    sound = new ClockAlarmSound();
  });

  afterEach(() => sound.stop());

  it("stays quiet for a sounding alarm until a person turns the sound on", async () => {
    sound.update([alert()]);
    await settle();

    expect(sound.status).toBe("off");
    expect(audio.startAlarmSound).not.toHaveBeenCalled();
  });

  it("plays a short tone when turned on, then the alarm, leaving the screen and vibration alone", async () => {
    playUntilStopped();
    sound.update([alert()]);
    await sound.enable();
    await settle();

    expect(sound.status).toBe("on");
    expect(played()).toEqual(["chime", WARNING_DEFAULT]);
    expect(audio.startAlarmSound).toHaveBeenLastCalledWith(null, {
      preventSleep: false,
      vibrate: false,
      urgency: AlarmUrgency.Warning,
    });
  });

  it("plays the urgent sound when the API names it for any sounding alarm", async () => {
    playUntilStopped();
    await sound.enable();
    sound.update([alert(), alert({ id: "b", sound: Sound.Urgent })]);
    await settle();

    expect(played()).toContain(URGENT_DEFAULT);
    expect(audio.startAlarmSound).toHaveBeenLastCalledWith(
      null,
      expect.objectContaining({ urgency: AlarmUrgency.Urgent })
    );
  });

  it("plays nothing for an alarm the API says does not sound, Seen or not", async () => {
    await sound.enable();
    sound.update([alert({ sounding: false, sound: undefined, seenHere: true })]);
    await settle();

    expect(played()).toEqual(["chime"]);
  });

  it("keeps sounding an alarm marked seen at this clock while the API says it sounds", async () => {
    playUntilStopped();
    await sound.enable();
    sound.update([alert({ seenHere: true })]);
    await settle();

    expect(played()).toContain(WARNING_DEFAULT);
  });

  it("stops when the API says the alarm no longer sounds", async () => {
    playUntilStopped();
    await sound.enable();
    sound.update([alert()]);
    await settle();
    sound.update([alert({ sounding: false, sound: undefined, acknowledged: true })]);

    expect(stop).toHaveBeenCalledOnce();
  });

  it("stops when the alarm clears", async () => {
    playUntilStopped();
    await sound.enable();
    sound.update([alert()]);
    await settle();
    sound.update([]);

    expect(stop).toHaveBeenCalledOnce();
  });

  it("stops cleanly, with no warning, when a more urgent playback drops its play", async () => {
    audio.startAlarmSound.mockReturnValue(null);
    const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
    await sound.enable();
    sound.update([alert()]);
    await settle();

    expect(() => sound.update([])).not.toThrow();
    expect(warn).not.toHaveBeenCalled();
    warn.mockRestore();
  });

  it("stops when a person turns the sound off, and forgets it for this device", async () => {
    playUntilStopped();
    await sound.enable();
    expect(localStorage.getItem(SOUND_ON_KEY)).toBe("on");
    sound.update([alert()]);
    await settle();
    sound.disable();

    expect(sound.status).toBe("off");
    expect(stop).toHaveBeenCalledOnce();
    expect(localStorage.getItem(SOUND_ON_KEY)).toBeNull();
  });

  it("starts the next play only after the last one stopped, so off and on never play two at once", async () => {
    playUntilStopped();
    sound.update([alert()]);
    await sound.enable();
    await settle();
    const before = audio.startAlarmSound.mock.calls.length;

    sound.disable();
    await sound.enable();
    await settle();

    // The stopped play ended before the new one began: one alarm play and one chime, in order.
    expect(played().slice(before)).toEqual(["chime", WARNING_DEFAULT]);
  });

  it("plays the sound again while the alarm keeps sounding", async () => {
    vi.useFakeTimers();
    try {
      await sound.enable();
      sound.update([alert()]);
      await vi.advanceTimersByTimeAsync(2000);

      expect(played().filter((id) => id === WARNING_DEFAULT).length).toBeGreaterThanOrEqual(2);
    } finally {
      sound.stop();
      vi.useRealTimers();
    }
  });

  it("asks for a press again when the browser stops the page's audio, and plays once it runs", async () => {
    let onChange: (running: boolean) => void = () => {};
    audio.watchAlarmAudio.mockImplementation((listener) => {
      onChange = listener;
      return () => {};
    });
    playUntilStopped();
    await sound.enable();
    sound.update([alert()]);
    await settle();

    onChange(false);
    expect(sound.status).toBe("interrupted");
    expect(stop).toHaveBeenCalledOnce();

    onChange(true);
    await settle();
    expect(sound.status).toBe("on");
  });

  it("asks the browser once each poll to start the audio again while an alarm sounds", async () => {
    let onChange: (running: boolean) => void = () => {};
    audio.watchAlarmAudio.mockImplementation((listener) => {
      onChange = listener;
      return () => {};
    });
    playUntilStopped();
    await sound.enable();
    sound.update([alert()]);
    await settle();
    onChange(false);
    audio.unlockAlarmAudio.mockClear();

    audio.unlockAlarmAudio.mockResolvedValue(false);
    sound.update([alert()]);
    await settle();
    expect(audio.unlockAlarmAudio).toHaveBeenCalledOnce();
    expect(sound.status).toBe("interrupted");

    sound.update([]);
    await settle();
    expect(audio.unlockAlarmAudio).toHaveBeenCalledOnce();

    audio.unlockAlarmAudio.mockResolvedValue(true);
    sound.update([alert()]);
    await settle();
    expect(audio.unlockAlarmAudio).toHaveBeenCalledTimes(2);
    expect(sound.status).toBe("on");
    await vi.waitFor(() => expect(played().filter((id) => id === WARNING_DEFAULT).length).toBe(2));
  });

  it("remembers on this device that the sound was on, and asks for a press after a reload", async () => {
    await sound.enable();

    const reloaded = new ClockAlarmSound();
    reloaded.update([alert()]);
    await settle();

    expect(reloaded.status).toBe("restore");
    expect(played()).toEqual(["chime"]);
  });

  it("says the sound is not available when the browser will not start audio, and lets a press try again", async () => {
    audio.unlockAlarmAudio.mockResolvedValueOnce(false);
    sound.update([alert()]);
    await sound.enable();

    expect(sound.status).toBe("unavailable");
    expect(audio.startAlarmSound).not.toHaveBeenCalled();

    await sound.enable();
    expect(sound.status).toBe("on");
  });

  it("keeps its alarm up at the urgency it sounds while it sounds, so a less urgent alarm goes to the banner", async () => {
    playUntilStopped();
    await sound.enable();
    sound.update([alert({ sound: Sound.Urgent })]);
    await settle();

    expect(clockAlarm().up).toBe(true);
    expect(clockAlarm().urgency).toBe(AlarmUrgency.Urgent);
    expect(channel.tracked.isOutrankedByAlarm(AlarmUrgency.Warning)).toBe(true);

    sound.update([alert()]);
    expect(clockAlarm().urgency).toBe(AlarmUrgency.Warning);

    sound.update([]);
    expect(clockAlarm().up).toBe(false);
    expect(channel.tracked.isOutrankedByAlarm(AlarmUrgency.Warning)).toBe(false);
  });

  it("does not play over the alarm that silenced it, and plays again from the beginning when it comes back", async () => {
    vi.useFakeTimers();
    try {
      let end: (() => void) | null = null;
      audio.startAlarmSound.mockImplementation((id: string | null) =>
        playback(
          id === "chime" ? Promise.resolve() : new Promise<void>((resolve) => (end = resolve))
        )
      );
      await sound.enable();
      sound.update([alert({ sound: Sound.Urgent })]);
      await vi.advanceTimersByTimeAsync(0);
      const urgentPlays = () => played().filter((id) => id === URGENT_DEFAULT).length;
      expect(urgentPlays()).toBe(1);

      clockAlarm().wait(AlarmUrgency.Urgent);
      end!();
      await vi.advanceTimersByTimeAsync(10_000);
      sound.update([alert({ sound: Sound.Urgent })]);
      await vi.advanceTimersByTimeAsync(10_000);
      expect(urgentPlays()).toBe(1);

      clockAlarm().comeBack();
      await vi.advanceTimersByTimeAsync(0);
      expect(urgentPlays()).toBe(2);
      expect(audio.startAlarmSound).toHaveBeenLastCalledWith(null, {
        preventSleep: false,
        vibrate: false,
        urgency: AlarmUrgency.Urgent,
      });
    } finally {
      sound.stop();
      vi.useRealTimers();
    }
  });

  it("waits when a more urgent alarm drops its play, and plays when it comes back", async () => {
    playUntilStopped();
    await sound.enable();
    audio.startAlarmSound.mockReturnValueOnce(null);
    sound.update([alert()]);
    await settle();
    expect(clockAlarm().waiting).toBe(true);

    clockAlarm().comeBack();
    await settle();

    expect(played().filter((id) => id === WARNING_DEFAULT)).toHaveLength(2);
  });

  it("says the sound is not available when starting audio fails", async () => {
    audio.unlockAlarmAudio.mockRejectedValue(new DOMException("No audio", "NotSupportedError"));
    await sound.enable();

    expect(sound.status).toBe("unavailable");
  });
});
