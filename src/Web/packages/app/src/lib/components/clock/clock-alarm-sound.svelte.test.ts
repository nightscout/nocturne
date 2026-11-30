import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { AlertRuleSeverity, type ClockAlertDto } from "@nocturne/api-client";

const audio = vi.hoisted(() => ({
  unlockAlarmAudio: vi.fn(async () => true),
  playAlarmSound: vi.fn(() => new Promise<void>(() => {})),
  stopAlarmSound: vi.fn(),
}));
vi.mock("#lib/audio/alarm-sounds.js", () => audio);

import { ClockAlarmSound, isSounding } from "./clock-alarm-sound.svelte.js";

const firing = (overrides: Partial<ClockAlertDto> = {}): ClockAlertDto => ({
  id: "a",
  ruleName: "Low",
  severity: AlertRuleSeverity.Warning,
  acknowledged: false,
  seenHere: false,
  ...overrides,
});

const settle = () => new Promise((resolve) => setTimeout(resolve, 0));

describe("ClockAlarmSound", () => {
  let sound: ClockAlarmSound;

  beforeEach(() => {
    audio.unlockAlarmAudio.mockReset();
    audio.unlockAlarmAudio.mockResolvedValue(true);
    audio.playAlarmSound.mockReset();
    audio.playAlarmSound.mockImplementation(() => new Promise<void>(() => {}));
    audio.stopAlarmSound.mockReset();
    sound = new ClockAlarmSound();
  });

  afterEach(() => sound.stop());

  it("stays quiet for a firing alarm until a person turns the sound on", async () => {
    sound.update([firing()]);
    await settle();

    expect(sound.status).toBe("off");
    expect(audio.playAlarmSound).not.toHaveBeenCalled();
  });

  it("plays once turned on while an alarm fires, and leaves the screen and vibration alone", async () => {
    sound.update([firing()]);
    await sound.enable();

    expect(sound.status).toBe("on");
    expect(audio.playAlarmSound).toHaveBeenCalledWith("alarm-default", {
      preventSleep: false,
      vibrate: false,
    });
  });

  it("plays the urgent sound when any loud alarm is critical", async () => {
    await sound.enable();
    sound.update([firing(), firing({ id: "b", severity: AlertRuleSeverity.Critical })]);

    expect(audio.playAlarmSound).toHaveBeenCalledWith("alarm-urgent", expect.anything());
  });

  it("stops when the alarm is acknowledged", async () => {
    await sound.enable();
    sound.update([firing()]);
    sound.update([firing({ acknowledged: true })]);

    expect(audio.stopAlarmSound).toHaveBeenCalledOnce();
  });

  it("stops when the alarm clears", async () => {
    await sound.enable();
    sound.update([firing()]);
    sound.update([]);

    expect(audio.stopAlarmSound).toHaveBeenCalledOnce();
  });

  it("stops when a person turns the sound off", async () => {
    await sound.enable();
    sound.update([firing()]);
    sound.disable();

    expect(sound.status).toBe("off");
    expect(audio.stopAlarmSound).toHaveBeenCalledOnce();
  });

  it("plays the sound again while the alarm stays loud", async () => {
    vi.useFakeTimers();
    try {
      audio.playAlarmSound.mockResolvedValue(undefined);
      await sound.enable();
      sound.update([firing()]);
      await vi.advanceTimersByTimeAsync(2000);

      expect(audio.playAlarmSound.mock.calls.length).toBeGreaterThanOrEqual(2);
    } finally {
      sound.stop();
      vi.useRealTimers();
    }
  });

  it("says the sound is not available when the browser will not start audio", async () => {
    audio.unlockAlarmAudio.mockResolvedValue(false);
    sound.update([firing()]);
    await sound.enable();

    expect(sound.status).toBe("unavailable");
    expect(audio.playAlarmSound).not.toHaveBeenCalled();
  });

  it("says the sound is not available when starting audio fails", async () => {
    audio.unlockAlarmAudio.mockRejectedValue(new DOMException("No audio", "NotSupportedError"));
    await sound.enable();

    expect(sound.status).toBe("unavailable");
  });
});

describe("isSounding", () => {
  it("is loud only while nobody acknowledged, snoozed, silenced or saw it here", () => {
    expect(isSounding(firing())).toBe(true);
    expect(isSounding(firing({ acknowledged: true }))).toBe(false);
    expect(isSounding(firing({ snoozedUntil: new Date().toISOString() }))).toBe(false);
    expect(isSounding(firing({ silencedAt: new Date().toISOString() }))).toBe(false);
    expect(isSounding(firing({ seenHere: true }))).toBe(false);
  });
});
