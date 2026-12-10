import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  AlarmUrgency,
  ClockAlarmSound as Sound,
  type ClockAlertDto,
} from "@nocturne/api-client";

const audio = vi.hoisted(() => ({
  unlockAlarmAudio: vi.fn(async () => true),
  playAlarmSound: vi.fn((_id: string, _options?: unknown) => Promise.resolve()),
  stopAlarmSound: vi.fn(),
  watchAlarmAudio: vi.fn((_onChange: (running: boolean) => void) => () => {}),
}));
vi.mock("#lib/audio/alarm-sounds.js", () => audio);

import { ClockAlarmSound, SOUND_ON_KEY } from "./clock-alarm-sound.svelte.js";

const alert = (overrides: Partial<ClockAlertDto> = {}): ClockAlertDto => ({
  id: "a",
  ruleName: "Low",
  sounding: true,
  sound: Sound.Alarm,
  ...overrides,
});

const settle = () => new Promise((resolve) => setTimeout(resolve, 0));
const played = () => audio.playAlarmSound.mock.calls.map(([id]) => id);

/** A play that lasts until `stopAlarmSound`, as a real alarm tone does. */
function playUntilStopped() {
  let stop: (() => void) | null = null;
  audio.playAlarmSound.mockImplementation((id: string) =>
    id === "chime" ? Promise.resolve() : new Promise<void>((resolve) => (stop = resolve))
  );
  audio.stopAlarmSound.mockImplementation(() => stop?.());
}

describe("ClockAlarmSound", () => {
  let sound: ClockAlarmSound;

  beforeEach(() => {
    localStorage.removeItem(SOUND_ON_KEY);
    audio.unlockAlarmAudio.mockReset();
    audio.unlockAlarmAudio.mockResolvedValue(true);
    audio.playAlarmSound.mockReset();
    audio.playAlarmSound.mockResolvedValue(undefined);
    audio.stopAlarmSound.mockReset();
    audio.watchAlarmAudio.mockReset();
    audio.watchAlarmAudio.mockReturnValue(() => {});
    sound = new ClockAlarmSound();
  });

  afterEach(() => sound.stop());

  it("stays quiet for a sounding alarm until a person turns the sound on", async () => {
    sound.update([alert()]);
    await settle();

    expect(sound.status).toBe("off");
    expect(audio.playAlarmSound).not.toHaveBeenCalled();
  });

  it("plays a short tone when turned on, then the alarm, leaving the screen and vibration alone", async () => {
    playUntilStopped();
    sound.update([alert()]);
    await sound.enable();
    await settle();

    expect(sound.status).toBe("on");
    expect(played()).toEqual(["chime", "alarm-default"]);
    expect(audio.playAlarmSound).toHaveBeenLastCalledWith("alarm-default", {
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

    expect(played()).toContain("alarm-urgent");
    expect(audio.playAlarmSound).toHaveBeenLastCalledWith(
      "alarm-urgent",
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

    expect(played()).toContain("alarm-default");
  });

  it("stops when the API says the alarm no longer sounds", async () => {
    playUntilStopped();
    await sound.enable();
    sound.update([alert()]);
    await settle();
    sound.update([alert({ sounding: false, sound: undefined, acknowledged: true })]);

    expect(audio.stopAlarmSound).toHaveBeenCalledOnce();
  });

  it("stops when the alarm clears", async () => {
    playUntilStopped();
    await sound.enable();
    sound.update([alert()]);
    await settle();
    sound.update([]);

    expect(audio.stopAlarmSound).toHaveBeenCalledOnce();
  });

  it("stops when a person turns the sound off, and forgets it for this device", async () => {
    playUntilStopped();
    await sound.enable();
    expect(localStorage.getItem(SOUND_ON_KEY)).toBe("on");
    sound.update([alert()]);
    await settle();
    sound.disable();

    expect(sound.status).toBe("off");
    expect(audio.stopAlarmSound).toHaveBeenCalledOnce();
    expect(localStorage.getItem(SOUND_ON_KEY)).toBeNull();
  });

  it("starts the next play only after the last one stopped, so off and on never play two at once", async () => {
    playUntilStopped();
    sound.update([alert()]);
    await sound.enable();
    await settle();
    const before = audio.playAlarmSound.mock.calls.length;

    sound.disable();
    await sound.enable();
    await settle();

    // The stopped play ended before the new one began: one alarm play and one chime, in order.
    expect(played().slice(before)).toEqual(["chime", "alarm-default"]);
  });

  it("plays the sound again while the alarm keeps sounding", async () => {
    vi.useFakeTimers();
    try {
      await sound.enable();
      sound.update([alert()]);
      await vi.advanceTimersByTimeAsync(2000);

      expect(played().filter((id) => id === "alarm-default").length).toBeGreaterThanOrEqual(2);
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
    expect(audio.stopAlarmSound).toHaveBeenCalledOnce();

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
    await vi.waitFor(() => expect(played().filter((id) => id === "alarm-default").length).toBe(2));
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
    expect(audio.playAlarmSound).not.toHaveBeenCalled();

    await sound.enable();
    expect(sound.status).toBe("on");
  });

  it("says the sound is not available when starting audio fails", async () => {
    audio.unlockAlarmAudio.mockRejectedValue(new DOMException("No audio", "NotSupportedError"));
    await sound.enable();

    expect(sound.status).toBe("unavailable");
  });
});
