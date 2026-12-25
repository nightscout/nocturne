import { afterEach, describe, expect, it, vi } from "vitest";
import {
  asCanonicalCustomSound,
  resolveCustomSoundType,
  CustomSoundRejectedError,
  MAX_CUSTOM_SOUND_SIZE_MB,
  type CustomSoundRejection,
} from "./alarm-sounds";
import { AlarmUrgency } from "#lib/api/index.js";

const WARNING = { urgency: AlarmUrgency.Warning };
const URGENT = { urgency: AlarmUrgency.Urgent };

const fileOf = (type: string, size = 1024, name = "sound") =>
  new File([new Uint8Array(size)], name, { type });

const rejectionOf = (file: File): CustomSoundRejection | undefined => {
  try {
    resolveCustomSoundType(file);
    return undefined;
  } catch (err) {
    if (err instanceof CustomSoundRejectedError) return err.reason;
    throw err;
  }
};

describe("resolveCustomSoundType", () => {
  it.each([
    "audio/mpeg",
    "audio/wav",
    "audio/ogg",
    "audio/flac",
    "audio/webm",
    "audio/mp4",
    "audio/aac",
  ])("accepts %s", (type) => {
    expect(rejectionOf(fileOf(type))).toBeUndefined();
  });

  it.each([
    ["audio/flac", "alarm.flac", "audio/flac"],
    ["", "alarm.FLAC", "audio/flac"],
    ["audio/x-flac", "a.flac", "audio/flac"],
    ["audio/vnd.dlna.adts", "a.aac", "audio/aac"],
    ["audio/x-m4a", "a.m4a", "audio/mp4"],
    ["video/webm", "a.webm", "audio/webm"],
  ])("resolves %j named %s to %s", (type, name, expected) => {
    expect(resolveCustomSoundType(fileOf(type, 1024, name))).toBe(expected);
  });

  it("rejects an unknown type with an unknown extension", () => {
    expect(rejectionOf(fileOf("video/mp4", 1024, "clip.mp4"))).toBe("unsupported-type");
    expect(rejectionOf(fileOf("", 1024, "notes"))).toBe("unsupported-type");
  });

  it("accepts a file exactly at the size limit and rejects one byte over", () => {
    const limit = MAX_CUSTOM_SOUND_SIZE_MB * 1024 * 1024;
    expect(rejectionOf(fileOf("audio/flac", limit))).toBeUndefined();
    expect(rejectionOf(fileOf("audio/flac", limit + 1))).toBe("too-large");
  });
});

describe("asCanonicalCustomSound", () => {
  it("returns a file already under its canonical type unchanged", () => {
    const file = fileOf("audio/flac", 1024, "alarm.flac");
    expect(asCanonicalCustomSound(file)).toBe(file);
  });

  it.each([
    ["", "alarm.FLAC", "audio/flac"],
    ["audio/vnd.dlna.adts", "a.aac", "audio/aac"],
  ])("re-types %j named %s as %s, keeping its bytes", async (type, name, expected) => {
    const file = new File([new Uint8Array([1, 2, 3])], name, { type });
    const audio = asCanonicalCustomSound(file);
    expect(audio.type).toBe(expected);
    expect(new Uint8Array(await audio.arrayBuffer())).toEqual(new Uint8Array([1, 2, 3]));
  });
});

class FakeAudioContext {
  static oscillators = 0;
  static gains = 0;
  static resumeGate: Promise<void> | undefined;
  static resumes = 0;
  get state() {
    return FakeAudioContext.resumeGate ? "suspended" : "running";
  }
  currentTime = 0;
  destination = {};
  resume = async () => {
    FakeAudioContext.resumes++;
    await FakeAudioContext.resumeGate;
  };
  createGain = () => ({
    made: ++FakeAudioContext.gains,
    gain: { setValueAtTime() {}, linearRampToValueAtTime() {} },
    connect() {},
    disconnect() {},
  });
  createOscillator = () => ({
    type: "sine",
    started: ++FakeAudioContext.oscillators,
    frequency: { setValueAtTime() {}, linearRampToValueAtTime() {} },
    connect() {},
    disconnect() {},
    start() {},
    stop() {},
  });
}

/** An Audio element that ends only when the test says so. */
class FakeAudio {
  static instances: FakeAudio[] = [];
  volume = 1;
  src: string;
  onended: (() => void) | null = null;
  onerror: (() => void) | null = null;
  constructor(src = "") {
    this.src = src;
    FakeAudio.instances.push(this);
  }
  play = async () => {};
  pause() {}
}

/** A wake lock the browser can let go of, as it does when the page is hidden. */
class FakeLock extends EventTarget {
  released = false;
  release = vi.fn(async () => {
    await this.onRelease();
    this.letGo();
  });
  constructor(private readonly onRelease: () => Promise<void>) {
    super();
  }
  letGo() {
    this.released = true;
    this.dispatchEvent(new Event("release"));
  }
}

const CUSTOM = "data:audio/wav;base64,AAAA";
const CUSTOM_ID = "custom-a";

async function loadPlayer() {
  FakeAudio.instances = [];
  FakeAudioContext.resumeGate = undefined;
  FakeAudioContext.resumes = 0;
  const vibrate = vi.fn((_pattern: VibratePattern) => true);
  const locks: FakeLock[] = [];
  const gate: { request?: Promise<void>; release?: Promise<void> } = {};
  vi.resetModules();
  vi.useFakeTimers();
  const page = new EventTarget() as EventTarget & { visibilityState: string };
  page.visibilityState = "visible";
  vi.stubGlobal("document", page);
  vi.stubGlobal("window", { AudioContext: FakeAudioContext });
  vi.stubGlobal("Audio", FakeAudio);
  vi.stubGlobal("localStorage", {
    getItem: () =>
      JSON.stringify([{ id: CUSTOM_ID, name: "A", fileName: "a.wav", dataUrl: CUSTOM }]),
  });
  vi.stubGlobal("navigator", {
    vibrate,
    wakeLock: {
      request: async () => {
        await gate.request;
        const lock = new FakeLock(async () => {
          await gate.release;
        });
        locks.push(lock);
        return lock;
      },
    },
  });
  const player = await import("./alarm-sounds");
  const flush = () => vi.advanceTimersByTimeAsync(10);
  const stoppedVibration = () => vibrate.mock.calls.some(([pattern]) => pattern === 0);
  const setVisibility = (state: "visible" | "hidden") => {
    page.visibilityState = state;
    if (state === "hidden") {
      for (const lock of locks.filter((l) => !l.released)) lock.letGo();
    }
    page.dispatchEvent(new Event("visibilitychange"));
  };
  return { ...player, vibrate, locks, gate, flush, stoppedVibration, setVisibility };
}

describe("a sound whose volume rises", () => {
  const RISING = { ...WARNING, volume: 100, ascending: true, startVolume: 20, vibrate: false };

  afterEach(() => {
    vi.unstubAllGlobals();
    vi.useRealTimers();
  });

  /** How long a built-in sound plays, in ms. */
  async function builtInLength(options: object): Promise<number> {
    const p = await loadPlayer();
    const from = performance.now();
    let length = -1;
    void p
      .playAlarmSound("alarm-urgent", { ...RISING, ...options })
      .then(() => (length = performance.now() - from));
    await vi.advanceTimersByTimeAsync(120_000);
    return length;
  }

  it("plays through the rise, then at its maximum for as long as it plays without one", async () => {
    const steady = await builtInLength({ ascending: false });
    const rising = await builtInLength({ ascendDurationSeconds: 30 });

    expect(steady).toBeLessThan(4_000);
    expect(rising).toBeGreaterThanOrEqual(30_000 + steady);
    expect(rising).toBeLessThan(30_000 + 2 * steady);
  });

  it("takes 30 seconds for a rise that states no time", async () => {
    expect(await builtInLength({})).toBeGreaterThan(30_000);
  });

  it("plays its usual length when the volume starts at its maximum or the rise takes no time", async () => {
    const steady = await builtInLength({ ascending: false });

    expect(await builtInLength({ startVolume: 100 })).toBe(steady);
    expect(await builtInLength({ ascendDurationSeconds: 0 })).toBe(steady);
  });

  it("stops in the rise when it is stopped", async () => {
    const p = await loadPlayer();
    let done = false;
    const playback = p.startAlarmSound("alarm-urgent", RISING)!;
    void playback.done.then(() => (done = true));
    await vi.advanceTimersByTimeAsync(10_000);
    expect(done).toBe(false);

    playback.stop();
    await vi.advanceTimersByTimeAsync(1_000);

    expect(done).toBe(true);
  });

  /** Plays the custom sound as one of `playMs`, and gives its element, whose `plays` counts. */
  async function custom(options: object, playMs: number) {
    const p = await loadPlayer();
    const state = { plays: 0, done: false, audio: undefined as FakeAudio | undefined };
    vi.stubGlobal(
      "Audio",
      class extends FakeAudio {
        play = async () => {
          state.audio = this;
          state.plays++;
          setTimeout(() => this.onended?.(), playMs);
        };
      }
    );
    const playback = p.startAlarmSound(CUSTOM_ID, { ...RISING, ...options })!;
    void playback.done.then(() => (state.done = true));
    await p.flush();
    return { state, playback };
  }

  it("repeats a custom sound until it has played once at its maximum", async () => {
    const { state } = await custom({ ascendDurationSeconds: 30 }, 2_000);
    expect(state.audio!.volume).toBeCloseTo(0.2, 1);

    await vi.advanceTimersByTimeAsync(15_000);
    expect(state.audio!.volume).toBeCloseTo(0.6, 1);
    await vi.advanceTimersByTimeAsync(15_100);
    expect(state.audio!.volume).toBe(1);
    expect(state.done).toBe(false);

    await vi.advanceTimersByTimeAsync(5_000);
    expect(state.done).toBe(true);
    expect(state.plays).toBe(16);
  });

  it("does not repeat a custom sound that is long at its maximum already", async () => {
    const { state } = await custom({ ascendDurationSeconds: 30 }, 180_000);
    await vi.advanceTimersByTimeAsync(200_000);

    expect(state).toMatchObject({ plays: 1, done: true });
  });

  it("plays a custom sound whose volume does not rise once", async () => {
    const { state } = await custom({ ascending: false }, 2_000);
    await vi.advanceTimersByTimeAsync(5_000);

    expect(state).toMatchObject({ plays: 1, done: true });
    expect(state.audio!.volume).toBe(1);
  });

  it("does not play a custom sound again after it is stopped", async () => {
    const { state, playback } = await custom({}, 2_000);
    playback.stop();
    await vi.advanceTimersByTimeAsync(5_000);

    expect(state).toMatchObject({ plays: 1, done: true });
  });
});

describe("a sound that plays until it is stopped", () => {
  const ENDLESS = { ...URGENT, vibrate: false, untilStopped: true };
  const HOUR = 3_600_000;

  afterEach(() => {
    FakeAudioContext.resumeGate = undefined;
    vi.unstubAllGlobals();
    vi.useRealTimers();
  });

  it("goes on for an hour, keeps the screen on, and ends when it is stopped", async () => {
    const p = await loadPlayer();
    let done = false;
    const playback = p.startAlarmSound("alarm-urgent", ENDLESS)!;
    void playback.done.then(() => (done = true));
    await vi.advanceTimersByTimeAsync(HOUR);
    const afterAnHour = FakeAudioContext.oscillators;
    await vi.advanceTimersByTimeAsync(5_000);
    expect(FakeAudioContext.oscillators).toBeGreaterThan(afterAnHour);
    expect(done).toBe(false);
    expect(p.locks[0].released).toBe(false);

    playback.stop();
    await vi.advanceTimersByTimeAsync(1_000);
    const afterStop = FakeAudioContext.oscillators;
    await vi.advanceTimersByTimeAsync(10_000);

    expect(done).toBe(true);
    expect(FakeAudioContext.oscillators).toBe(afterStop);
    expect(p.locks[0].released).toBe(true);
  });

  it("asks the browser again to start audio it holds back", async () => {
    const p = await loadPlayer();
    FakeAudioContext.resumeGate = new Promise(() => {});
    const playback = p.startAlarmSound("alarm-urgent", ENDLESS)!;
    await vi.advanceTimersByTimeAsync(20_000);
    expect(FakeAudioContext.resumes).toBeGreaterThan(2);

    FakeAudioContext.resumeGate = undefined;
    await vi.advanceTimersByTimeAsync(5_000);
    const resumes = FakeAudioContext.resumes;
    await vi.advanceTimersByTimeAsync(20_000);
    expect(FakeAudioContext.resumes).toBe(resumes);
    playback.stop();
  });

  it("goes on when a later try to start audio is refused", async () => {
    const p = await loadPlayer();
    let done = false;
    const playback = p.startAlarmSound("alarm-urgent", ENDLESS)!;
    void playback.done.then(() => (done = true));
    await p.flush();
    const refused = Promise.reject(new Error("interrupted"));
    refused.catch(() => {});
    FakeAudioContext.resumeGate = refused;
    await vi.advanceTimersByTimeAsync(20_000);

    expect(done).toBe(false);
    playback.stop();
  });

  it("sounds when the first try to start audio is refused and a later one is not", async () => {
    const p = await loadPlayer();
    const refused = Promise.reject(new Error("interrupted"));
    refused.catch(() => {});
    FakeAudioContext.resumeGate = refused;
    let failed = false;
    const playback = p.startAlarmSound("alarm-urgent", ENDLESS)!;
    playback.done.catch(() => (failed = true));
    await p.flush();
    FakeAudioContext.resumeGate = undefined;
    const before = FakeAudioContext.oscillators;
    await vi.advanceTimersByTimeAsync(5_000);

    expect(failed).toBe(false);
    expect(FakeAudioContext.oscillators).toBeGreaterThan(before);
    playback.stop();
  });

  /** Plays the custom sound as one of 2 s, each play answered by `answer`. */
  async function customEndless(answer: (play: number) => Promise<void>, options: object = {}) {
    const p = await loadPlayer();
    const state = {
      plays: 0,
      done: false,
      error: undefined as unknown,
      pause: () => {},
      fail: () => {},
    };
    vi.stubGlobal(
      "Audio",
      class extends FakeAudio {
        paused = true;
        play = async () => {
          this.paused = false;
          state.pause = () => (this.paused = true);
          state.fail = () => this.onerror?.();
          try {
            await answer(++state.plays);
          } catch (err) {
            this.paused = true;
            throw err;
          }
          setTimeout(() => this.onended?.(), 2_000);
        };
      }
    );
    const playback = p.startAlarmSound(CUSTOM_ID, { ...ENDLESS, ...options })!;
    playback.done.then(
      () => (state.done = true),
      (err: unknown) => (state.error = err)
    );
    await p.flush();
    return { p, state, playback };
  }

  it("plays a custom sound again and again until it is stopped", async () => {
    const { state, playback } = await customEndless(async () => {});
    await vi.advanceTimersByTimeAsync(HOUR);
    expect(state.plays).toBeGreaterThan(1_700);
    expect(state.done).toBe(false);

    playback.stop();
    await vi.advanceTimersByTimeAsync(5_000);
    expect(state.done).toBe(true);
  });

  const refusal = (name: string) => Promise.reject(new DOMException("refused", name));

  it("plays a custom sound as soon as the browser lets it", async () => {
    let held = true;
    const { state, playback } = await customEndless((play) =>
      held || play === 1 ? refusal("NotAllowedError") : Promise.resolve()
    );
    await vi.advanceTimersByTimeAsync(5_000);
    expect(state).toMatchObject({ done: false, error: undefined });
    expect(state.plays).toBeGreaterThan(2);
    held = false;
    await vi.advanceTimersByTimeAsync(200);
    const plays = state.plays;
    await vi.advanceTimersByTimeAsync(1_000);

    expect(state.plays).toBe(plays);
    expect(state.done).toBe(false);
    playback.stop();
  });

  it("plays a custom sound on after the browser pauses it", async () => {
    const { state, playback } = await customEndless(async () => {});
    state.pause();
    await vi.advanceTimersByTimeAsync(200);

    expect(state.plays).toBe(2);
    playback.stop();
  });

  it.each([
    ["cannot be decoded", () => refusal("NotSupportedError"), () => {}],
    ["breaks off", () => Promise.resolve(), (fail: () => void) => fail()],
  ])(
    "plays the default sound until it is stopped in place of a custom sound that %s, and vibrates once",
    async (_name, answer, then) => {
      vi.spyOn(console, "warn").mockImplementation(() => {});
      const { p, state, playback } = await customEndless(answer, { vibrate: true });
      then(state.fail);
      await p.flush();
      expect(p.vibrate.mock.calls.filter(([pattern]) => Array.isArray(pattern))).toHaveLength(1);
      await vi.advanceTimersByTimeAsync(5_000);
      const { oscillators } = FakeAudioContext;
      await vi.advanceTimersByTimeAsync(5_000);

      expect(FakeAudioContext.oscillators).toBeGreaterThan(oscillators);
      expect(state).toMatchObject({ plays: 1, done: false, error: undefined });
      expect(p.locks).toHaveLength(1);
      expect(p.locks[0].release).not.toHaveBeenCalled();

      playback.stop();
      await vi.advanceTimersByTimeAsync(5_000);
      expect(state.done).toBe(true);
      expect(p.locks[0].release).toHaveBeenCalled();
    }
  );

  it("plays nothing in place of a broken custom sound that was stopped", async () => {
    const { state, playback } = await customEndless(async () => {});
    const { oscillators } = FakeAudioContext;
    state.fail();
    playback.stop();
    await vi.advanceTimersByTimeAsync(5_000);

    expect(FakeAudioContext.oscillators).toBe(oscillators);
    expect(state.done).toBe(true);
  });

  it("reports a custom sound that a preview cannot play, and one held back that is not endless", async () => {
    vi.spyOn(console, "warn").mockImplementation(() => {});
    const { p } = await customEndless(() => refusal("NotSupportedError"));
    p.stopAlarmSound();
    await expect(p.previewAlarmSound(CUSTOM_ID)).rejects.toMatchObject({
      name: "NotSupportedError",
    });

    const once = await customEndless(() => refusal("NotAllowedError"), { untilStopped: false });
    expect(once.state.error).toMatchObject({ name: "NotAllowedError" });
  });
});

describe("a vibration without a sound", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    vi.useRealTimers();
  });

  it("vibrates the given pattern and makes no sound", async () => {
    const p = await loadPlayer();
    const gainsBefore = FakeAudioContext.gains;

    void p.vibrateAlarm({ ...URGENT, vibrationPattern: [200] });
    await p.flush();

    expect(p.vibrate).toHaveBeenCalledWith([200]);
    expect(FakeAudioContext.gains).toBe(gainsBefore);
  });

  it("vibrates the unserved pattern when it is given none", async () => {
    const p = await loadPlayer();

    void p.vibrateAlarm(URGENT);
    await p.flush();
    expect(p.vibrate).toHaveBeenLastCalledWith([200, 100, 200]);

    void p.vibrateAlarm({ ...URGENT, vibrationPattern: [50] });
    await p.flush();
    expect(p.vibrate).toHaveBeenLastCalledWith([50]);
  });

  it("vibrates with a built-in sound unless the playback says not to", async () => {
    const p = await loadPlayer();

    void p.playAlarmSound("beep", {
      ...URGENT,
      vibrate: false,
      vibrationPattern: [200],
    });
    await p.flush();
    expect(p.vibrate).not.toHaveBeenCalledWith([200]);

    void p.playAlarmSound("beep", { ...URGENT, vibrationPattern: [200] });
    await p.flush();
    expect(p.vibrate).toHaveBeenCalledWith([200]);
  });

  it("is dropped while a more urgent playback runs", async () => {
    const p = await loadPlayer();
    void p.playAlarmSound("alarm-urgent", {
      ...URGENT,
      untilStopped: true,
    });
    await p.flush();
    p.vibrate.mockClear();

    const dropped = p.vibrateAlarm({ ...WARNING, vibrationPattern: [200] });
    await p.flush();

    expect(dropped).toBeNull();
    expect(p.vibrate).not.toHaveBeenCalledWith([200]);
  });

  it("replaces a sound of the same urgency and stops its tones", async () => {
    const p = await loadPlayer();
    void p.playAlarmSound("alarm-urgent", {
      ...WARNING,
      untilStopped: true,
    });
    await p.flush();

    void p.vibrateAlarm(WARNING);
    await p.flush();
    const afterReplaced = FakeAudioContext.oscillators;
    await vi.advanceTimersByTimeAsync(10_000);

    expect(FakeAudioContext.oscillators).toBe(afterReplaced);
  });

  it("holds the channel while an urgent one repeats, until it is stopped", async () => {
    const p = await loadPlayer();
    void p.vibrateAlarm(URGENT);
    await vi.advanceTimersByTimeAsync(10_000);
    const gainsBefore = FakeAudioContext.gains;

    await p.playAlarmSound("beep", WARNING);
    expect(FakeAudioContext.gains).toBe(gainsBefore);

    p.stopAlarmSound();
    void p.playAlarmSound("beep", WARNING);
    await p.flush();
    expect(FakeAudioContext.gains).toBeGreaterThan(gainsBefore);
  });

  it("takes no channel on a device that cannot vibrate", async () => {
    const p = await loadPlayer();
    const { vibrate: _vibrate, ...cannotVibrate } = navigator as unknown as Record<string, unknown>;
    vi.stubGlobal("navigator", cannotVibrate);
    void p.vibrateAlarm(URGENT);
    await p.flush();
    const gainsBefore = FakeAudioContext.gains;

    void p.playAlarmSound("beep", WARNING);
    await p.flush();

    expect(FakeAudioContext.gains).toBeGreaterThan(gainsBefore);
  });

  it("is replaced by a sound of the same urgency, which stops the vibration", async () => {
    const p = await loadPlayer();
    void p.vibrateAlarm(WARNING);
    await p.flush();
    p.vibrate.mockClear();

    void p.playAlarmSound("beep", WARNING);
    await p.flush();

    expect(p.stoppedVibration()).toBe(true);
  });

  it("gives back a handle that stops it", async () => {
    const p = await loadPlayer();
    const playback = p.vibrateAlarm(URGENT);
    await p.flush();
    p.vibrate.mockClear();

    playback?.stop();

    expect(p.stoppedVibration()).toBe(true);
  });
});

describe("playback ownership of the wake lock and vibration", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    vi.useRealTimers();
  });

  it("leaves a built-in alarm's wake lock and vibration alone when a preview it stopped ends", async () => {
    const p = await loadPlayer();
    void p.playAlarmSound(CUSTOM_ID, WARNING);
    await p.flush();
    const preview = FakeAudio.instances[FakeAudio.instances.length - 1];
    void p.playAlarmSound("alarm-urgent", {
      ...WARNING,
      untilStopped: true,
    });
    await p.flush();
    const alarmLock = p.locks[p.locks.length - 1];
    p.vibrate.mockClear();
    alarmLock.release.mockClear();

    preview.onended?.();
    await p.flush();

    expect(p.stoppedVibration()).toBe(false);
    expect(alarmLock.release).not.toHaveBeenCalled();
  });

  it("leaves the newer built-in alarm's wake lock and vibration alone when an older one ends", async () => {
    const p = await loadPlayer();
    void p.playAlarmSound("alarm-urgent", WARNING);
    await p.flush();
    void p.playAlarmSound("alarm-urgent", {
      ...WARNING,
      untilStopped: true,
    });
    await p.flush();
    const newerLock = p.locks[p.locks.length - 1];
    p.vibrate.mockClear();
    newerLock.release.mockClear();

    await vi.advanceTimersByTimeAsync(5_000);

    expect(p.stoppedVibration()).toBe(false);
    expect(newerLock.release).not.toHaveBeenCalled();
  });

  it("stops an older built-in alarm's tones when a newer one starts", async () => {
    const p = await loadPlayer();
    void p.playAlarmSound("alarm-urgent", {
      ...WARNING,
      untilStopped: true,
    });
    await p.flush();
    void p.playAlarmSound("alarm-urgent", WARNING);
    await vi.advanceTimersByTimeAsync(10_000);
    const afterNewerEnded = FakeAudioContext.oscillators;

    await vi.advanceTimersByTimeAsync(10_000);

    expect(FakeAudioContext.oscillators).toBe(afterNewerEnded);
  });

  it("releases a wake lock the browser grants after its playback was stopped", async () => {
    const p = await loadPlayer();
    let grant!: () => void;
    p.gate.request = new Promise<void>((resolve) => (grant = resolve));
    void p.playAlarmSound("beep", URGENT);
    await p.flush();

    p.stopAlarmSound();
    grant();
    await p.flush();

    expect(p.locks).toHaveLength(1);
    expect(p.locks[0].release).toHaveBeenCalled();
  });

  it("releases a wake lock granted late to a superseded playback, makes no more sound for it and keeps the newer lock", async () => {
    const p = await loadPlayer();
    let grant!: () => void;
    p.gate.request = new Promise<void>((resolve) => (grant = resolve));
    void p.playAlarmSound("alarm-urgent", WARNING);
    await p.flush();
    p.gate.request = undefined;
    void p.playAlarmSound("alarm-urgent", {
      ...WARNING,
      untilStopped: true,
    });
    await p.flush();
    const newerLock = p.locks[p.locks.length - 1];
    const gainsBefore = FakeAudioContext.gains;
    p.vibrate.mockClear();

    grant();
    await p.flush();

    expect(p.vibrate).not.toHaveBeenCalled();
    expect(FakeAudioContext.gains).toBe(gainsBefore);
    expect(p.locks).toHaveLength(2);
    const staleLock = p.locks[1];
    expect(staleLock).not.toBe(newerLock);
    expect(staleLock.release).toHaveBeenCalled();
    expect(newerLock.release).not.toHaveBeenCalled();
  });

  it("makes no sound for a built-in playback a newer one superseded while its audio was resuming", async () => {
    const p = await loadPlayer();
    let resumed!: () => void;
    FakeAudioContext.resumeGate = new Promise<void>((resolve) => (resumed = resolve));
    const older = p.playAlarmSound("alarm-urgent", {
      ...WARNING,
      preventSleep: false,
    });
    await p.flush();
    FakeAudioContext.resumeGate = undefined;
    void p.playAlarmSound("alarm-urgent", {
      ...WARNING,
      preventSleep: false,
      untilStopped: true,
    });
    await p.flush();
    const gainsBefore = FakeAudioContext.gains;

    resumed();
    await older;

    expect(FakeAudioContext.gains).toBe(gainsBefore);
  });

  it("takes no wake lock and makes no sound for a custom playback a newer one superseded while its sound was loading", async () => {
    const p = await loadPlayer();
    const opening: { onerror?: () => void; error?: unknown }[] = [];
    vi.stubGlobal("indexedDB", {
      open: () => {
        const request: { onerror?: () => void; error?: unknown } = {};
        opening.push(request);
        return request;
      },
    });
    vi.stubGlobal("localStorage", {
      getItem: () =>
        JSON.stringify([{ id: "custom-a", name: "A", fileName: "a.wav", dataUrl: CUSTOM }]),
    });
    const older = p.playAlarmSound("custom-a", WARNING);
    await p.flush();
    void p.playAlarmSound("alarm-urgent", {
      ...WARNING,
      untilStopped: true,
    });
    await p.flush();
    expect(p.locks).toHaveLength(1);

    opening[0].onerror?.();
    await older;

    expect(p.locks).toHaveLength(1);
    expect(FakeAudio.instances).toHaveLength(0);
  });

  it("releases the newer playback's wake lock when it ends, though the older lock's release settles after the newer lock is held", async () => {
    const p = await loadPlayer();
    void p.playAlarmSound("alarm-urgent", WARNING);
    await p.flush();
    let settle!: () => void;
    p.gate.release = new Promise<void>((resolve) => (settle = resolve));
    void p.playAlarmSound("alarm-urgent", {
      ...WARNING,
    });
    await p.flush();
    const newerLock = p.locks[p.locks.length - 1];
    p.gate.release = undefined;

    settle();
    await p.flush();
    await vi.advanceTimersByTimeAsync(10_000);

    expect(newerLock.release).toHaveBeenCalled();
  });

  it("releases the wake lock and stops the vibration when the current alarm ends", async () => {
    const p = await loadPlayer();
    void p.playAlarmSound("alarm-urgent", WARNING);
    await p.flush();
    const lock = p.locks[p.locks.length - 1];

    await vi.advanceTimersByTimeAsync(5_000);

    expect(p.stoppedVibration()).toBe(true);
    expect(lock.release).toHaveBeenCalled();
  });

  it("releases the wake lock and stops the vibration when the current custom sound ends", async () => {
    const p = await loadPlayer();
    void p.playAlarmSound(CUSTOM_ID, WARNING);
    await p.flush();
    const lock = p.locks[p.locks.length - 1];

    FakeAudio.instances[FakeAudio.instances.length - 1].onended?.();
    await p.flush();

    expect(p.stoppedVibration()).toBe(true);
    expect(lock.release).toHaveBeenCalled();
  });
});

describe("an urgent playback and a less urgent one", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    vi.useRealTimers();
  });

  const settled = (promise: Promise<void>) => {
    const state = { done: false };
    void promise.then(() => (state.done = true));
    return state;
  };

  it("keeps an urgent built-in playback sounding when a less urgent one starts", async () => {
    const p = await loadPlayer();
    const urgent = settled(p.playAlarmSound("alarm-urgent", { ...URGENT, untilStopped: true }));
    await p.flush();
    const urgentLock = p.locks[0];
    p.vibrate.mockClear();

    const warning = p.playAlarmSound("chime", {
      ...WARNING,
      vibrationPattern: [100, 50, 100],
    });
    await warning;
    await vi.advanceTimersByTimeAsync(10_000);
    const midway = FakeAudioContext.oscillators;
    await vi.advanceTimersByTimeAsync(5_000);

    expect(FakeAudioContext.oscillators).toBeGreaterThan(midway);
    expect(urgent.done).toBe(false);
    expect(p.locks).toHaveLength(1);
    expect(urgentLock.release).not.toHaveBeenCalled();
    expect(p.vibrate).not.toHaveBeenCalledWith([100, 50, 100]);
    p.stopAlarmSound();
  });

  it("drops the less urgent playback without playing or queueing it", async () => {
    const p = await loadPlayer();
    void p.playAlarmSound("alarm-urgent", {
      ...URGENT,
    });
    await p.flush();
    const gainsBefore = FakeAudioContext.gains;

    await p.playAlarmSound("chime", WARNING);
    await vi.advanceTimersByTimeAsync(20_000);

    expect(FakeAudioContext.gains).toBe(gainsBefore);
  });

  it("keeps an urgent custom playback going when a less urgent sound starts", async () => {
    const p = await loadPlayer();
    const urgent = settled(p.playAlarmSound(CUSTOM_ID, URGENT));
    await p.flush();

    await p.playAlarmSound(CUSTOM_ID, WARNING);
    await p.playAlarmSound("chime", WARNING);
    await p.flush();

    expect(FakeAudio.instances).toHaveLength(1);
    expect(FakeAudio.instances[0].src).toBe(CUSTOM);
    expect(urgent.done).toBe(false);
    FakeAudio.instances[0].onended?.();
    await p.flush();
    expect(urgent.done).toBe(true);
  });

  it("drops a less urgent playback while an urgent one plays with its wake lock request still pending", async () => {
    const p = await loadPlayer();
    let grant!: () => void;
    p.gate.request = new Promise<void>((resolve) => (grant = resolve));
    const urgent = settled(p.playAlarmSound("alarm-urgent", { ...URGENT, untilStopped: true }));
    await p.flush();
    const oscillatorsBefore = FakeAudioContext.oscillators;

    await p.playAlarmSound("chime", WARNING);
    grant();
    await vi.advanceTimersByTimeAsync(1_000);

    expect(p.locks).toHaveLength(1);
    expect(FakeAudioContext.oscillators).toBeGreaterThan(oscillatorsBefore);
    expect(urgent.done).toBe(false);
    p.stopAlarmSound();
  });

  it("replaces an urgent playback with another urgent one", async () => {
    const p = await loadPlayer();
    const first = settled(p.playAlarmSound("alarm-urgent", { ...URGENT, untilStopped: true }));
    await p.flush();

    void p.playAlarmSound("alarm-urgent", URGENT);
    await vi.advanceTimersByTimeAsync(10_000);
    const afterSecondEnded = FakeAudioContext.oscillators;
    await vi.advanceTimersByTimeAsync(10_000);

    expect(first.done).toBe(true);
    expect(FakeAudioContext.oscillators).toBe(afterSecondEnded);
  });

  it("still drops a less urgent playback after the urgent one it replaced has wound down", async () => {
    const p = await loadPlayer();
    void p.playAlarmSound("alarm-urgent", {
      ...URGENT,
      untilStopped: true,
    });
    await p.flush();
    const second = settled(p.playAlarmSound("alarm-urgent", { ...URGENT, untilStopped: true }));
    await vi.advanceTimersByTimeAsync(1_000);

    await p.playAlarmSound("chime", WARNING);
    await vi.advanceTimersByTimeAsync(10_000);
    const midway = FakeAudioContext.oscillators;
    await vi.advanceTimersByTimeAsync(5_000);

    expect(FakeAudioContext.oscillators).toBeGreaterThan(midway);
    expect(second.done).toBe(false);
    p.stopAlarmSound();
  });

  it("replaces a warning playback with an urgent one", async () => {
    const p = await loadPlayer();
    const warning = settled(p.playAlarmSound("alarm-default", { ...WARNING, untilStopped: true }));
    await p.flush();

    void p.playAlarmSound("alarm-urgent", URGENT);
    await vi.advanceTimersByTimeAsync(10_000);
    const afterUrgentEnded = FakeAudioContext.oscillators;
    await vi.advanceTimersByTimeAsync(10_000);

    expect(warning.done).toBe(true);
    expect(p.locks).toHaveLength(2);
    expect(FakeAudioContext.oscillators).toBe(afterUrgentEnded);
  });

  it("lets a custom urgent playback replace a warning one", async () => {
    const p = await loadPlayer();
    void p.playAlarmSound(CUSTOM_ID, WARNING);
    await p.flush();

    void p.playAlarmSound(CUSTOM_ID, URGENT);
    await p.flush();

    expect(FakeAudio.instances).toHaveLength(2);
    expect(FakeAudio.instances[0].src).toBe("");
    expect(FakeAudio.instances[1].src).toBe(CUSTOM);
  });

  it("stops an urgent playback on stop, and a later warning plays", async () => {
    const p = await loadPlayer();
    const urgent = settled(p.playAlarmSound("alarm-urgent", { ...URGENT, untilStopped: true }));
    await p.flush();

    p.stopAlarmSound();
    await p.flush();
    const afterStop = FakeAudioContext.oscillators;
    const warning = settled(p.playAlarmSound("chime", WARNING));
    await vi.advanceTimersByTimeAsync(5_000);

    expect(urgent.done).toBe(true);
    expect(FakeAudioContext.oscillators).toBeGreaterThan(afterStop);
    expect(warning.done).toBe(true);
  });

  it("stops a playback by its own handle", async () => {
    const p = await loadPlayer();
    const playback = p.startAlarmSound("alarm-urgent", {
      ...URGENT,
      untilStopped: true,
    });
    const urgent = settled(playback!.done);
    await p.flush();

    playback!.stop();
    await vi.advanceTimersByTimeAsync(1_000);

    expect(urgent.done).toBe(true);
    expect(p.locks[0].release).toHaveBeenCalled();
  });

  it("leaves the playback that replaced it running when an older handle stops", async () => {
    const p = await loadPlayer();
    const older = p.startAlarmSound("alarm-urgent", {
      ...URGENT,
      untilStopped: true,
    });
    await p.flush();
    const newer = p.startAlarmSound("alarm-urgent", {
      ...URGENT,
      untilStopped: true,
    });
    const running = settled(newer!.done);
    await p.flush();
    const newerLock = p.locks[p.locks.length - 1];
    p.vibrate.mockClear();

    older!.stop();
    await vi.advanceTimersByTimeAsync(5_000);
    const midway = FakeAudioContext.oscillators;
    await vi.advanceTimersByTimeAsync(5_000);

    expect(FakeAudioContext.oscillators).toBeGreaterThan(midway);
    expect(running.done).toBe(false);
    expect(newerLock.release).not.toHaveBeenCalled();
    expect(p.stoppedVibration()).toBe(false);
    p.stopAlarmSound();
  });

  it("gives no handle for a playback it drops", async () => {
    const p = await loadPlayer();
    void p.playAlarmSound("alarm-urgent", {
      ...URGENT,
      untilStopped: true,
    });
    await p.flush();

    expect(p.startAlarmSound("chime", WARNING)).toBeNull();
    p.stopAlarmSound();
  });

  it("stops a playback by its own handle only up to a given urgency", async () => {
    const p = await loadPlayer();
    const urgent = p.startAlarmSound("alarm-urgent", {
      ...URGENT,
      untilStopped: true,
    });
    const urgentSounding = settled(urgent!.done);
    await p.flush();

    urgent!.stopUpTo(AlarmUrgency.Warning);
    await vi.advanceTimersByTimeAsync(1_000);
    expect(urgentSounding.done).toBe(false);

    urgent!.stopUpTo(AlarmUrgency.Urgent);
    await vi.advanceTimersByTimeAsync(1_000);
    expect(urgentSounding.done).toBe(true);

    const warning = p.startAlarmSound("alarm-default", {
      ...WARNING,
      untilStopped: true,
    });
    const warningSounding = settled(warning!.done);
    await p.flush();

    warning!.stopUpTo(AlarmUrgency.Warning);
    await vi.advanceTimersByTimeAsync(1_000);
    expect(warningSounding.done).toBe(true);
  });

  it("plays a warning once an urgent playback that did not vibrate has ended", async () => {
    const p = await loadPlayer();
    const urgent = p.playAlarmSound("alarm-urgent", {
      ...URGENT,
      vibrate: false,
    });
    await vi.advanceTimersByTimeAsync(10_000);
    await urgent;
    const afterUrgent = FakeAudioContext.oscillators;

    void p.playAlarmSound("chime", WARNING);
    await vi.advanceTimersByTimeAsync(5_000);

    expect(FakeAudioContext.oscillators).toBeGreaterThan(afterUrgent);
  });

  it("releases the wake lock and the vibration when the audio context cannot start", async () => {
    const p = await loadPlayer();
    vi.stubGlobal("window", {
      AudioContext: class {
        constructor() {
          throw new Error("no audio");
        }
      },
    });
    p.vibrate.mockClear();

    await expect(p.playAlarmSound("chime", WARNING)).rejects.toThrow("no audio");

    expect(p.locks).toHaveLength(1);
    expect(p.locks[0].release).toHaveBeenCalled();
    expect(p.stoppedVibration()).toBe(true);
  });

  it("releases the wake lock and the vibration when a custom sound's audio element cannot be made", async () => {
    const p = await loadPlayer();
    vi.stubGlobal(
      "Audio",
      class {
        constructor() {
          throw new Error("no element");
        }
      }
    );
    p.vibrate.mockClear();

    await expect(p.playAlarmSound(CUSTOM_ID, WARNING)).rejects.toThrow("no element");

    expect(p.locks).toHaveLength(1);
    expect(p.locks[0].release).toHaveBeenCalled();
    expect(p.stoppedVibration()).toBe(true);
  });

  it("plays a warning after an urgent playback that failed", async () => {
    const p = await loadPlayer();
    vi.stubGlobal("localStorage", { getItem: () => null });
    await expect(p.previewAlarmSound("custom-missing")).rejects.toBeInstanceOf(
      p.AlarmSoundNotFoundError
    );

    void p.playAlarmSound("chime", WARNING);
    await vi.advanceTimersByTimeAsync(5_000);

    expect(FakeAudioContext.oscillators).toBeGreaterThan(0);
  });
});

describe("how long a playback vibrates", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    vi.useRealTimers();
    vi.restoreAllMocks();
  });

  /** "beep" plays for about 1.3 s. */
  const BEEP_PATTERN = [200];
  const BEEP_URGENT = { ...URGENT, vibrationPattern: BEEP_PATTERN };
  const BEEP_WARNING = { ...WARNING, vibrationPattern: BEEP_PATTERN };

  const passes = (vibrate: ReturnType<typeof vi.fn>, pattern: number[] = BEEP_PATTERN) =>
    vibrate.mock.calls.filter(([given]) => JSON.stringify(given) === JSON.stringify(pattern))
      .length;

  it("repeats an urgent vibration after the sound has ended, until the playback is stopped", async () => {
    const p = await loadPlayer();
    const sound = p.playAlarmSound("beep", BEEP_URGENT);
    await vi.advanceTimersByTimeAsync(10_000);
    await sound;

    expect(passes(p.vibrate)).toBeGreaterThanOrEqual(5);
    expect(p.vibrate).toHaveBeenLastCalledWith(BEEP_PATTERN);
    expect(p.locks[0].release).not.toHaveBeenCalled();

    p.stopAlarmSound();
    p.vibrate.mockClear();
    await vi.advanceTimersByTimeAsync(10_000);

    expect(passes(p.vibrate)).toBe(0);
    expect(p.locks[0].release).toHaveBeenCalled();
  });

  it("stops repeating an urgent vibration when a playback replaces it", async () => {
    const p = await loadPlayer();
    void p.playAlarmSound("beep", BEEP_URGENT);
    await vi.advanceTimersByTimeAsync(5_000);

    void p.playAlarmSound("chime", { ...URGENT, vibrate: false });
    p.vibrate.mockClear();
    await vi.advanceTimersByTimeAsync(10_000);

    expect(passes(p.vibrate)).toBe(0);
  });

  it("stops repeating an urgent vibration when its own handle stops it", async () => {
    const p = await loadPlayer();
    const playback = p.startAlarmSound("beep", BEEP_URGENT);
    await vi.advanceTimersByTimeAsync(5_000);

    playback!.stop();
    p.vibrate.mockClear();
    await vi.advanceTimersByTimeAsync(10_000);

    expect(passes(p.vibrate)).toBe(0);
  });

  it("drops a warning while an urgent vibration still repeats after its sound has ended", async () => {
    const p = await loadPlayer();
    await Promise.all([p.playAlarmSound("beep", BEEP_URGENT), vi.advanceTimersByTimeAsync(5_000)]);
    const gainsBefore = FakeAudioContext.gains;

    await p.playAlarmSound("chime", WARNING);

    expect(FakeAudioContext.gains).toBe(gainsBefore);
    p.stopAlarmSound();
  });

  it("keeps a newer urgent vibration repeating when an older sound's wake lock release settles after it started", async () => {
    const p = await loadPlayer();
    let settle!: () => void;
    p.gate.release = new Promise<void>((resolve) => (settle = resolve));
    void p.playAlarmSound("beep", BEEP_WARNING);
    await vi.advanceTimersByTimeAsync(5_000);
    expect(p.locks[0].release).toHaveBeenCalled();

    void p.vibrateAlarm(BEEP_URGENT);
    await p.flush();
    p.gate.release = undefined;
    settle();
    p.vibrate.mockClear();
    await vi.advanceTimersByTimeAsync(10_000);

    expect(passes(p.vibrate)).toBeGreaterThanOrEqual(5);
    p.stopAlarmSound();
  });

  it("takes the wake lock of an urgent repeat again each time the page is shown, until it is stopped", async () => {
    const p = await loadPlayer();
    const playback = p.vibrateAlarm(BEEP_URGENT);
    await p.flush();
    expect(p.locks).toHaveLength(1);

    p.setVisibility("hidden");
    await p.flush();
    expect(p.locks).toHaveLength(1);

    p.setVisibility("visible");
    await p.flush();
    expect(p.locks).toHaveLength(2);
    expect(p.locks[1].released).toBe(false);

    p.setVisibility("hidden");
    p.setVisibility("visible");
    await p.flush();
    expect(p.locks).toHaveLength(3);

    playback!.stop();
    await p.flush();
    expect(p.locks[2].release).toHaveBeenCalled();

    p.setVisibility("hidden");
    p.setVisibility("visible");
    await p.flush();
    expect(p.locks).toHaveLength(3);
  });

  it("re-requests only the newest urgent repeat's wake lock when the page is shown", async () => {
    const p = await loadPlayer();
    void p.vibrateAlarm(BEEP_URGENT);
    await p.flush();
    void p.vibrateAlarm(BEEP_URGENT);
    await p.flush();
    expect(p.locks).toHaveLength(2);
    expect(p.locks[0].release).toHaveBeenCalled();

    p.setVisibility("hidden");
    p.setVisibility("visible");
    await p.flush();

    expect(p.locks).toHaveLength(3);
    p.stopAlarmSound();
  });

  it("repeats an urgent vibration without a sound, holding the wake lock until it is stopped", async () => {
    const p = await loadPlayer();
    const pattern = [200, 100, 200];
    const playback = p.vibrateAlarm({ ...URGENT, vibrationPattern: pattern });
    await vi.advanceTimersByTimeAsync(10_000);

    expect(passes(p.vibrate, pattern)).toBe(7);
    expect(p.locks).toHaveLength(1);
    expect(p.locks[0].release).not.toHaveBeenCalled();

    playback!.stop();
    await p.flush();

    expect(p.locks[0].release).toHaveBeenCalled();
  });

  it.each([
    ["one pulse", [1000], 1100],
    ["more than one pulse", [200, 100, 200], 1500],
  ])("repeats a pattern of %s after its pass and its pause", async (_kind, pattern, periodMs) => {
    const p = await loadPlayer();
    void p.vibrateAlarm({ ...URGENT, vibrationPattern: pattern });
    await p.flush();
    expect(passes(p.vibrate, pattern)).toBe(1);

    await vi.advanceTimersByTimeAsync(periodMs - 11);
    expect(passes(p.vibrate, pattern)).toBe(1);
    await vi.advanceTimersByTimeAsync(1);
    expect(passes(p.vibrate, pattern)).toBe(2);
    p.stopAlarmSound();
  });

  it("takes no wake lock for a warning vibration without a sound", async () => {
    const p = await loadPlayer();
    void p.vibrateAlarm(BEEP_WARNING);
    await vi.advanceTimersByTimeAsync(5_000);

    expect(passes(p.vibrate)).toBe(1);
    expect(p.locks).toHaveLength(0);
  });

  it("repeats an urgent custom sound's vibration after the sound has ended", async () => {
    const p = await loadPlayer();
    void p.playAlarmSound(CUSTOM_ID, URGENT);
    await p.flush();
    FakeAudio.instances[0].onended?.();
    await vi.advanceTimersByTimeAsync(10_000);

    expect(passes(p.vibrate, [200, 100, 200])).toBeGreaterThanOrEqual(5);
    p.stopAlarmSound();
  });

  it("vibrates a warning once", async () => {
    const p = await loadPlayer();
    void p.playAlarmSound("beep", BEEP_WARNING);
    await vi.advanceTimersByTimeAsync(10_000);
    expect(p.vibrate).toHaveBeenLastCalledWith(0);
    void p.vibrateAlarm(BEEP_WARNING);
    await vi.advanceTimersByTimeAsync(10_000);

    expect(passes(p.vibrate)).toBe(2);
  });

  it("vibrates a preview once, though it plays as urgent", async () => {
    const p = await loadPlayer();
    void p.previewAlarmSound("beep", { vibrationPattern: BEEP_PATTERN });
    await vi.advanceTimersByTimeAsync(10_000);

    expect(passes(p.vibrate)).toBe(1);
    expect(p.vibrate).toHaveBeenLastCalledWith(0);
  });

  it("neither vibrates nor holds the channel or a wake lock for a pattern with no positive duration", async () => {
    const p = await loadPlayer();

    expect(p.vibrateAlarm({ ...URGENT, vibrationPattern: [] })).toBeNull();
    expect(p.vibrateAlarm({ ...URGENT, vibrationPattern: [0, 0] })).toBeNull();
    await p.flush();
    expect(p.locks).toHaveLength(0);

    await Promise.all([
      p.playAlarmSound("beep", { ...URGENT, vibrationPattern: [0, 0] }),
      vi.advanceTimersByTimeAsync(5_000),
    ]);
    expect(p.vibrate.mock.calls.filter(([given]) => given !== 0)).toHaveLength(0);
    expect(p.locks[0].release).toHaveBeenCalled();

    const gainsBefore = FakeAudioContext.gains;
    void p.playAlarmSound("chime", WARNING);
    await p.flush();
    expect(FakeAudioContext.gains).toBeGreaterThan(gainsBefore);
  });

  it("names its notification after the sound unless the playback names it", async () => {
    const p = await loadPlayer();
    const shown: { title: string; body?: string; tag?: string }[] = [];
    class FakeNotification {
      static permission = "granted";
      constructor(title: string, options: NotificationOptions) {
        shown.push({ title, body: options.body, tag: options.tag });
      }
      close() {}
    }
    vi.stubGlobal("Notification", FakeNotification);
    vi.stubGlobal("window", {
      AudioContext: FakeAudioContext,
      Notification: FakeNotification,
    });
    const notify = { ...WARNING, showNotification: true };

    await Promise.all([p.playAlarmSound("beep", notify), vi.advanceTimersByTimeAsync(5_000)]);
    await Promise.all([
      p.playAlarmSound("beep", {
        ...notify,
        notificationTitle: "Low",
        notificationBody: "Check now",
      }),
      vi.advanceTimersByTimeAsync(5_000),
    ]);
    void p.playAlarmSound(CUSTOM_ID, notify);
    await p.flush();

    expect(shown).toEqual([
      { title: "Beep", body: "Simple beep", tag: "alarm-beep" },
      { title: "Low", body: "Check now", tag: "alarm-beep" },
      { title: "Alarm", body: "Custom alarm sound", tag: "alarm-custom" },
    ]);
    p.stopAlarmSound();
  });

  it("takes no wake lock and shows no notification for a preview unless it asks", async () => {
    const p = await loadPlayer();
    const notifications: string[] = [];
    class FakeNotification {
      static permission = "granted";
      constructor(title: string) {
        notifications.push(title);
      }
      close() {}
    }
    vi.stubGlobal("Notification", FakeNotification);
    vi.stubGlobal("window", {
      AudioContext: FakeAudioContext,
      Notification: FakeNotification,
    });

    await Promise.all([p.previewAlarmSound("beep"), vi.advanceTimersByTimeAsync(5_000)]);
    expect(p.locks).toHaveLength(0);
    expect(notifications).toHaveLength(0);

    await Promise.all([
      p.previewAlarmSound("beep", {
        preventSleep: true,
        showNotification: true,
      }),
      vi.advanceTimersByTimeAsync(5_000),
    ]);
    expect(p.locks).toHaveLength(1);
    expect(notifications).toHaveLength(1);
  });

  it("vibrates a custom sound with the default pattern, and a given pattern over it", async () => {
    const p = await loadPlayer();

    void p.playAlarmSound(CUSTOM_ID, WARNING);
    await p.flush();
    expect(p.vibrate).toHaveBeenLastCalledWith([200, 100, 200]);

    void p.playAlarmSound(CUSTOM_ID, { ...WARNING, vibrationPattern: [50] });
    await p.flush();
    expect(p.vibrate).toHaveBeenLastCalledWith([50]);
  });
});

describe("how loud and how long a playback is", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    vi.useRealTimers();
    vi.restoreAllMocks();
  });

  /** The gain a built-in sound starts at, and the one it rises to with the seconds that takes. */
  async function gainOf(options: { volume?: number; ascending?: boolean; startVolume?: number }) {
    const p = await loadPlayer();
    const set = vi.fn();
    const rise = vi.fn();
    class GainContext extends FakeAudioContext {
      override createGain = () => ({
        made: 1,
        gain: { setValueAtTime: set, linearRampToValueAtTime: rise },
        connect() {},
        disconnect() {},
      });
    }
    vi.stubGlobal("window", { AudioContext: GainContext });
    void p.playAlarmSound("beep", { ...WARNING, ascendDurationSeconds: 20, ...options });
    await p.flush();
    p.stopAlarmSound();
    return { start: set.mock.calls[0]?.[0] as number, rise: rise.mock.calls };
  }

  it("plays a built-in sound in proportion to its volume, and at 80 % when none is given", async () => {
    const full = await gainOf({ volume: 100 });
    const half = await gainOf({ volume: 50 });
    const unset = await gainOf({});

    expect(full.start).toBeGreaterThan(0);
    expect(half.start).toBeCloseTo(full.start * 0.5);
    expect(unset.start).toBeCloseTo(full.start * 0.8);
    expect(full.rise).toEqual([]);
  });

  it("raises an ascending built-in sound from its start volume to its volume over the time given", async () => {
    const full = await gainOf({ volume: 100 });
    const ascending = await gainOf({ volume: 60, ascending: true, startVolume: 10 });

    expect(ascending.start).toBeCloseTo(full.start * 0.1);
    expect(ascending.rise).toEqual([[expect.closeTo(full.start * 0.6), 20]]);
  });

  it("raises an ascending custom sound from its start volume to its volume over the time given", async () => {
    const p = await loadPlayer();
    void p.playAlarmSound(CUSTOM_ID, {
      ...WARNING,
      volume: 60,
      ascending: true,
      startVolume: 10,
      ascendDurationSeconds: 20,
    });
    await p.flush();
    const [audio] = FakeAudio.instances;

    expect(audio.volume).toBeCloseTo(0.1);
    await vi.advanceTimersByTimeAsync(10_000);
    expect(audio.volume).toBeCloseTo(0.35, 1);
    await vi.advanceTimersByTimeAsync(20_000);
    expect(audio.volume).toBeCloseTo(0.6);
    p.stopAlarmSound();
  });

  it("repeats a sound for about the time asked for", async () => {
    const p = await loadPlayer();
    const ended = vi.fn();
    void p.playAlarmSound("alert", { ...WARNING, minDurationSeconds: 60 }).then(ended);

    await vi.advanceTimersByTimeAsync(59_500);
    expect(ended).not.toHaveBeenCalled();
    await vi.advanceTimersByTimeAsync(2_000);
    expect(ended).toHaveBeenCalledOnce();
  });
});

describe("a system notification", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    vi.useRealTimers();
  });

  it("stays until the person acts on it, and brings the page forward when clicked", async () => {
    const p = await loadPlayer();
    const focus = vi.fn();
    const close = vi.fn();
    const given = vi.fn();
    class FakeNotification {
      static permission = "granted";
      onclick: (() => void) | null = null;
      close = close;
      constructor(title: string, options: NotificationOptions) {
        given(title, options);
      }
    }
    vi.stubGlobal("Notification", FakeNotification);
    vi.stubGlobal("window", { Notification: FakeNotification, focus });

    const shown = p.createSystemNotification("Urgent low", "52", "alert-a", false);

    expect(given).toHaveBeenCalledExactlyOnceWith(
      "Urgent low",
      expect.objectContaining({
        body: "52",
        tag: "alert-a",
        silent: false,
        requireInteraction: true,
      })
    );
    shown?.onclick?.(new Event("click") as PointerEvent);
    expect(focus).toHaveBeenCalledOnce();
    expect(close).toHaveBeenCalledOnce();
  });
});

describe("a sound that cannot be found", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    vi.useRealTimers();
    vi.restoreAllMocks();
  });

  /** The tags of the notifications shown, which name the built-in sound that played. */
  async function loadNotifyingPlayer() {
    const p = await loadPlayer();
    const tags: (string | undefined)[] = [];
    class FakeNotification {
      static permission = "granted";
      constructor(_title: string, options: NotificationOptions) {
        tags.push(options.tag);
      }
      close() {}
    }
    vi.stubGlobal("Notification", FakeNotification);
    vi.stubGlobal("window", {
      AudioContext: FakeAudioContext,
      Notification: FakeNotification,
    });
    const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
    return { ...p, tags, warn };
  }

  it.each([
    ["an unknown built-in", "no-such-sound", URGENT, "alarm-alarm-urgent"],
    ["an unknown built-in", "no-such-sound", WARNING, "alarm-alarm-default"],
    ["a missing custom", "custom-gone", URGENT, "alarm-alarm-urgent"],
    ["a missing custom", "custom-gone", WARNING, "alarm-alarm-default"],
  ])(
    "plays the urgency's default sound for %s id, vibrates and logs the id",
    async (_kind, soundId, urgency, tag) => {
      const p = await loadNotifyingPlayer();
      const gainsBefore = FakeAudioContext.gains;

      const playback = p.startAlarmSound(soundId, {
        ...urgency,
        showNotification: true,
        vibrationPattern: [300],
      });
      await p.flush();

      expect(playback).not.toBeNull();
      expect(p.tags).toEqual([tag]);
      expect(FakeAudioContext.gains).toBe(gainsBefore + 1);
      expect(p.vibrate).toHaveBeenCalledWith([300]);
      expect(p.locks).toHaveLength(1);
      expect(p.warn).toHaveBeenCalledTimes(1);
      expect(p.warn).toHaveBeenCalledWith(expect.stringContaining(soundId));
      p.stopAlarmSound();
    }
  );

  it("plays the urgency's default sound for a playback that names no sound, and logs nothing", async () => {
    const p = await loadNotifyingPlayer();

    void p.playAlarmSound(null, { ...URGENT, showNotification: true });
    await p.flush();
    p.stopAlarmSound();
    void p.playAlarmSound(null, { ...WARNING, showNotification: true });
    await p.flush();

    expect(p.tags).toEqual(["alarm-alarm-urgent", "alarm-alarm-default"]);
    expect(p.warn).not.toHaveBeenCalled();
    p.stopAlarmSound();
  });

  it("repeats an urgent fallback's vibration and holds the channel until it is stopped", async () => {
    const p = await loadNotifyingPlayer();
    const playback = p.startAlarmSound("custom-gone", { ...URGENT, vibrationPattern: [300] });
    await vi.advanceTimersByTimeAsync(10_000);

    expect(p.vibrate.mock.calls.filter(([given]) => given !== 0).length).toBeGreaterThan(1);
    expect(p.startAlarmSound("chime", WARNING)).toBeNull();

    playback!.stop();
    expect(p.startAlarmSound("chime", WARNING)).not.toBeNull();
    p.stopAlarmSound();
  });

  it("plays nothing in place of a missing custom sound when it was stopped while the sound loaded", async () => {
    const p = await loadNotifyingPlayer();
    const gainsBefore = FakeAudioContext.gains;

    const playback = p.startAlarmSound("custom-gone", { ...URGENT, showNotification: true });
    playback!.stop();
    await p.flush();

    expect(FakeAudioContext.gains).toBe(gainsBefore);
    expect(p.tags).toEqual([]);
    expect(p.locks).toHaveLength(0);
  });

  it("plays nothing in place of a missing sound for a preview", async () => {
    const p = await loadNotifyingPlayer();
    const gainsBefore = FakeAudioContext.gains;

    await expect(p.previewAlarmSound("no-such-sound")).rejects.toBeInstanceOf(
      p.AlarmSoundNotFoundError
    );
    await expect(p.previewAlarmSound("custom-gone")).rejects.toBeInstanceOf(
      p.AlarmSoundNotFoundError
    );

    expect(FakeAudioContext.gains).toBe(gainsBefore);
  });
});

describe("a preview and a tracked alarm", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    vi.useRealTimers();
    vi.restoreAllMocks();
  });

  const IN_APP = { ...URGENT, vibrationPattern: [400], untilStopped: true };

  async function inAppUnderPreview() {
    const p = await loadPlayer();
    const inApp = p.trackAlarm();
    inApp.play("alarm-high", IN_APP);
    await p.flush();
    const preview = p.previewAlarmSound("beep");
    await p.flush();
    expect(inApp.waiting).toBe(true);
    p.vibrate.mockClear();
    return { p, inApp, preview };
  }

  it("brings the alarm back when the preview ends by itself", async () => {
    const { p, inApp, preview } = await inAppUnderPreview();

    await Promise.all([preview, vi.advanceTimersByTimeAsync(5_000)]);

    expect(inApp.waiting).toBe(false);
    expect(p.vibrate).toHaveBeenLastCalledWith([400]);
    p.stopAlarmSound();
  });

  it("brings the alarm back when stopPreview stops the preview", async () => {
    const { p, inApp, preview } = await inAppUnderPreview();

    p.stopPreview();
    await Promise.all([preview, vi.advanceTimersByTimeAsync(5_000)]);

    expect(inApp.waiting).toBe(false);
    expect(p.vibrate).toHaveBeenLastCalledWith([400]);
    p.stopAlarmSound();
  });

  it.each(["no-such-sound", "custom-gone"])(
    "never stops or replays a playing alarm for a preview of the missing sound %s",
    async (soundId) => {
      const p = await loadPlayer();
      vi.spyOn(console, "warn").mockImplementation(() => {});
      const inApp = p.trackAlarm();
      inApp.play("alarm-high", IN_APP);
      await p.flush();
      p.vibrate.mockClear();
      const gainsBefore = FakeAudioContext.gains;

      await expect(p.previewAlarmSound(soundId)).rejects.toBeInstanceOf(p.AlarmSoundNotFoundError);
      await p.flush();

      expect(inApp.waiting).toBe(false);
      expect(p.vibrate).not.toHaveBeenCalled();
      expect(FakeAudioContext.gains).toBe(gainsBefore);
      p.stopAlarmSound();
    }
  );

  it("stops the second preview when stopPreview is called after the first one ended", async () => {
    const { p, inApp, preview } = await inAppUnderPreview();
    const second = p.previewAlarmSound("chime", { untilStopped: true });
    await vi.advanceTimersByTimeAsync(1_000);
    await preview;
    p.vibrate.mockClear();

    p.stopPreview();
    await p.flush();

    expect(p.vibrate).toHaveBeenCalledWith(0);
    expect(inApp.waiting).toBe(false);
    expect(p.vibrate).toHaveBeenLastCalledWith([400]);
    await Promise.all([second, vi.advanceTimersByTimeAsync(5_000)]);
    p.stopAlarmSound();
  });

  it("leaves a playing alarm alone when stopPreview is called with no preview playing", async () => {
    const p = await loadPlayer();
    const inApp = p.trackAlarm();
    inApp.play("alarm-high", IN_APP);
    await p.flush();
    p.vibrate.mockClear();

    p.stopPreview();
    await p.flush();

    expect(inApp.waiting).toBe(false);
    expect(p.vibrate).not.toHaveBeenCalledWith(0);
    p.stopAlarmSound();
  });

  it("leaves the alarm that replaced a preview alone when stopPreview is called", async () => {
    const { p, inApp, preview } = await inAppUnderPreview();
    const takeover = p.startAlarmSound("alarm-urgent", { ...URGENT, vibrationPattern: [700] });
    await p.flush();
    p.vibrate.mockClear();

    p.stopPreview();
    await Promise.all([preview, vi.advanceTimersByTimeAsync(5_000)]);

    expect(takeover).not.toBeNull();
    expect(p.vibrate).not.toHaveBeenCalledWith(0);
    expect(inApp.waiting).toBe(true);
    p.stopAlarmSound();
  });

  it("gives a missing built-in and a missing custom sound the same rejection", async () => {
    const p = await loadPlayer();
    vi.spyOn(console, "warn").mockImplementation(() => {});

    const builtIn = await p.previewAlarmSound("no-such-sound").catch((e: unknown) => e);
    const custom = await p.previewAlarmSound("custom-gone").catch((e: unknown) => e);

    expect(builtIn).toBeInstanceOf(p.AlarmSoundNotFoundError);
    expect(custom).toBeInstanceOf(p.AlarmSoundNotFoundError);
    expect(builtIn).toMatchObject({ soundId: "no-such-sound" });
    expect(custom).toMatchObject({ soundId: "custom-gone" });
  });
});

describe("isSoundOnThisBrowser", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    vi.useRealTimers();
  });

  it.each([
    ["no sound id", null, true],
    ["an undefined sound id", undefined, true],
    ["a built-in id", "chime", true],
    ["a stored custom id", CUSTOM_ID, true],
    ["a custom id that is not stored", "custom-gone", false],
    ["an id that is neither built-in nor custom", "alarm-renamed", false],
  ])("answers for %s", async (_kind, soundId, expected) => {
    const p = await loadPlayer();

    expect(await p.isSoundOnThisBrowser(soundId)).toBe(expected);
  });
});

describe("tracked alarms", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    vi.useRealTimers();
    vi.restoreAllMocks();
  });

  const IN_APP = { ...URGENT, vibrationPattern: [400], untilStopped: true };
  const TAKEOVER = { ...URGENT, vibrationPattern: [700], untilStopped: true };

  /** Starts an in-app alarm, then a takeover that replaces its sound. */
  async function inAppUnderTakeover() {
    const p = await loadPlayer();
    const inApp = p.trackAlarm();
    const takeover = p.trackAlarm();
    inApp.play("alarm-high", IN_APP);
    await p.flush();
    takeover.play("alarm-urgent", TAKEOVER);
    await p.flush();
    p.vibrate.mockClear();
    return { p, inApp, takeover };
  }

  it("makes an urgent alarm wait when another urgent alarm replaces its sound", async () => {
    const { p, inApp, takeover } = await inAppUnderTakeover();

    expect(inApp.waiting).toBe(true);
    expect(takeover.waiting).toBe(false);
    p.stopAlarmSound();
  });

  it("brings the in-app alarm back from the beginning when the takeover that replaced it is lowered", async () => {
    const { p, inApp, takeover } = await inAppUnderTakeover();
    const gainsBefore = FakeAudioContext.gains;
    const locksBefore = p.locks.length;

    takeover.lower();
    await p.flush();

    expect(inApp.waiting).toBe(false);
    expect(FakeAudioContext.gains).toBe(gainsBefore + 1);
    expect(p.vibrate).toHaveBeenLastCalledWith([400]);
    expect(p.locks).toHaveLength(locksBefore + 1);
    p.stopAlarmSound();
  });

  it("keeps the in-app alarm silent while a takeover stays up after a stop of every playback, and brings it back when the takeover goes", async () => {
    const { p, inApp, takeover } = await inAppUnderTakeover();

    p.stopAlarmSound();
    takeover.renew(AlarmUrgency.Urgent);
    await vi.advanceTimersByTimeAsync(1_000);
    const silent = FakeAudioContext.oscillators;
    await vi.advanceTimersByTimeAsync(10_000);
    expect(FakeAudioContext.oscillators).toBe(silent);
    expect(inApp.waiting).toBe(true);

    takeover.lower();
    await p.flush();
    expect(inApp.waiting).toBe(false);
    expect(p.vibrate).toHaveBeenLastCalledWith([400]);
    p.stopAlarmSound();
  });

  it("brings the in-app alarm back when the takeover's playback stops by its own handle", async () => {
    const p = await loadPlayer();
    const inApp = p.trackAlarm();
    inApp.play("alarm-high", IN_APP);
    await p.flush();
    const takeover = p.startAlarmSound("alarm-urgent", TAKEOVER);
    await p.flush();
    p.vibrate.mockClear();

    takeover!.stop();
    await p.flush();

    expect(inApp.waiting).toBe(false);
    expect(p.vibrate).toHaveBeenLastCalledWith([400]);
    p.stopAlarmSound();
  });

  it("brings the takeover back after a stop of every playback when the in-app alarm that replaced it is lowered", async () => {
    const p = await loadPlayer();
    const takeover = p.trackAlarm();
    const inApp = p.trackAlarm();
    takeover.play("alarm-urgent", TAKEOVER);
    await p.flush();
    inApp.play("alarm-high", IN_APP);
    await p.flush();
    p.vibrate.mockClear();

    p.stopAlarmSound();
    expect(p.vibrate).toHaveBeenLastCalledWith(0);
    inApp.lower();
    await p.flush();

    expect(takeover.waiting).toBe(false);
    expect(p.vibrate).toHaveBeenLastCalledWith([700]);
    p.stopAlarmSound();
  });

  it("calls the alarm's own return in place of a replay", async () => {
    const p = await loadPlayer();
    const returned = vi.fn();
    const inApp = p.trackAlarm(returned);
    const takeover = p.trackAlarm();
    inApp.play("alarm-high", IN_APP);
    await p.flush();
    takeover.play("alarm-urgent", TAKEOVER);
    await p.flush();
    const gainsBefore = FakeAudioContext.gains;

    takeover.lower();
    await p.flush();

    expect(returned).toHaveBeenCalledTimes(1);
    expect(FakeAudioContext.gains).toBe(gainsBefore);
  });

  it("brings a waiting less urgent alarm back only once no more urgent alarm is up", async () => {
    const p = await loadPlayer();
    const urgent = p.trackAlarm();
    const returned = vi.fn();
    const banner = p.trackAlarm(returned);
    urgent.show(AlarmUrgency.Urgent);
    banner.wait(AlarmUrgency.Warning);
    const other = p.startAlarmSound("beep", URGENT);
    other!.stop();

    expect(returned).not.toHaveBeenCalled();
    expect(banner.waiting).toBe(true);

    urgent.lower();

    expect(returned).toHaveBeenCalledTimes(1);
    expect(banner.waiting).toBe(false);
  });

  it("brings back the most urgent waiting alarm first, then the one that began to wait last", async () => {
    const p = await loadPlayer();
    const calls: string[] = [];
    const warning = p.trackAlarm(() => calls.push("warning"));
    const first = p.trackAlarm(() => calls.push("first"));
    const second = p.trackAlarm(() => calls.push("second"));
    warning.wait(AlarmUrgency.Warning);
    first.wait(AlarmUrgency.Urgent);
    second.wait(AlarmUrgency.Urgent);
    const blocker = p.trackAlarm();
    blocker.show(AlarmUrgency.Urgent);

    blocker.lower();
    expect(calls).toEqual(["second"]);
    second.lower();
    expect(calls).toEqual(["second", "first"]);
    first.lower();
    expect(calls).toEqual(["second", "first", "warning"]);
  });

  it("stops the sound it played again by its own stopUpTo", async () => {
    const { p, inApp, takeover } = await inAppUnderTakeover();
    takeover.lower();
    await p.flush();
    p.vibrate.mockClear();

    inApp.stopUpTo(AlarmUrgency.Urgent);

    expect(p.vibrate).toHaveBeenLastCalledWith(0);
  });

  it("does not play an earlier alarm again once the surface renews it", async () => {
    const { p, inApp, takeover } = await inAppUnderTakeover();

    inApp.renew(AlarmUrgency.Urgent);
    expect(inApp.waiting).toBe(false);
    inApp.wait(AlarmUrgency.Urgent);
    const gainsBefore = FakeAudioContext.gains;
    takeover.lower();
    await p.flush();

    expect(inApp.waiting).toBe(false);
    expect(FakeAudioContext.gains).toBe(gainsBefore);
  });

  it("logs a sound that fails when it plays again", async () => {
    const p = await loadPlayer();
    const inApp = p.trackAlarm();
    const takeover = p.trackAlarm();
    inApp.play(CUSTOM_ID, IN_APP);
    await p.flush();
    takeover.play("alarm-urgent", TAKEOVER);
    await p.flush();
    vi.stubGlobal(
      "Audio",
      class {
        constructor() {
          throw new Error("no element");
        }
      }
    );
    const warn = vi.spyOn(console, "warn").mockImplementation(() => {});

    takeover.lower();
    await p.flush();

    expect(warn).toHaveBeenCalledWith("The alarm did not play again", expect.any(Error));
  });

  it("orders waiting alarms by when they began to wait, not by when they were put up", async () => {
    const p = await loadPlayer();
    const calls: string[] = [];
    const a = p.trackAlarm(() => calls.push("a"));
    const b = p.trackAlarm(() => calls.push("b"));
    const warning = p.trackAlarm(() => calls.push("warning"));
    a.show(AlarmUrgency.Urgent);
    b.show(AlarmUrgency.Urgent);
    warning.show(AlarmUrgency.Warning);
    b.wait(AlarmUrgency.Urgent);
    a.wait(AlarmUrgency.Urgent);
    warning.wait(AlarmUrgency.Warning);
    const blocker = p.trackAlarm();
    blocker.show(AlarmUrgency.Urgent);

    blocker.lower();
    expect(calls).toEqual(["a"]);
    a.lower();
    expect(calls).toEqual(["a", "b"]);
    b.lower();
    expect(calls).toEqual(["a", "b", "warning"]);
  });

  it("brings back the alarm whose sound was replaced last", async () => {
    const p = await loadPlayer();
    const calls: string[] = [];
    const first = p.trackAlarm(() => calls.push("first"));
    const second = p.trackAlarm(() => calls.push("second"));
    const takeover = p.trackAlarm();
    first.play("alarm-high", IN_APP);
    await p.flush();
    second.play("alarm-high", IN_APP);
    await p.flush();
    takeover.play("alarm-urgent", TAKEOVER);
    await p.flush();

    takeover.lower();

    expect(calls).toEqual(["second"]);
    expect(first.waiting).toBe(true);
    p.stopAlarmSound();
  });

  it("brings back the less urgent alarm dropped last when the urgent one is lowered", async () => {
    const p = await loadPlayer();
    const calls: string[] = [];
    const urgent = p.trackAlarm();
    const older = p.trackAlarm(() => calls.push("older"));
    const newer = p.trackAlarm(() => calls.push("newer"));
    urgent.play("alarm-urgent", TAKEOVER);
    await p.flush();
    older.play("chime", WARNING);
    newer.play("chime", WARNING);

    urgent.lower();

    expect(calls).toEqual(["newer"]);
    expect(older.waiting).toBe(true);
  });

  it("does not play an alarm again when its own playback is stopped by its handle", async () => {
    const p = await loadPlayer();
    const takeover = p.trackAlarm();
    const playback = takeover.play("alarm-urgent", TAKEOVER);
    await p.flush();
    const gainsBefore = FakeAudioContext.gains;

    playback!.stop();
    await p.flush();

    expect(takeover.waiting).toBe(false);
    expect(FakeAudioContext.gains).toBe(gainsBefore);
  });

  it("keeps the alarm that owns the sound when a waiting alarm is lowered", async () => {
    const p = await loadPlayer();
    const inApp = p.trackAlarm();
    const banner = p.trackAlarm();
    inApp.play("alarm-high", IN_APP);
    await p.flush();
    banner.wait(AlarmUrgency.Warning);
    banner.lower();
    const other = p.startAlarmSound("alarm-urgent", TAKEOVER);
    await p.flush();
    p.vibrate.mockClear();

    other!.stop();
    await p.flush();

    expect(inApp.waiting).toBe(false);
    expect(p.vibrate).toHaveBeenLastCalledWith([400]);
    p.stopAlarmSound();
  });

  it("brings back an alarm that only vibrates by vibrating again", async () => {
    const p = await loadPlayer();
    const silent = p.trackAlarm();
    const takeover = p.trackAlarm();
    silent.vibrate({ urgency: AlarmUrgency.Urgent, vibrationPattern: [300] });
    await p.flush();
    takeover.play("alarm-urgent", TAKEOVER);
    await p.flush();
    expect(silent.waiting).toBe(true);
    p.vibrate.mockClear();

    takeover.lower();
    await p.flush();

    expect(silent.waiting).toBe(false);
    expect(p.vibrate).toHaveBeenLastCalledWith([300]);
    p.stopAlarmSound();
  });

  it("does not make an alarm wait when its vibration does not vibrate", async () => {
    const p = await loadPlayer();
    const silent = p.trackAlarm();

    expect(silent.vibrate({ urgency: AlarmUrgency.Urgent, vibrationPattern: [0] })).toBeNull();
    expect(silent.waiting).toBe(false);
  });

  it("brings back an alarm that never played without playing anything", async () => {
    const p = await loadPlayer();
    const urgent = p.trackAlarm();
    const banner = p.trackAlarm();
    urgent.show(AlarmUrgency.Urgent);
    banner.wait(AlarmUrgency.Warning);

    expect(() => urgent.lower()).not.toThrow();
    expect(banner.waiting).toBe(false);
  });

  it("does not bring back an alarm whose sound ended by itself", async () => {
    const p = await loadPlayer();
    const inApp = p.trackAlarm();
    inApp.play("beep", { ...URGENT, vibrate: false });
    await vi.advanceTimersByTimeAsync(5_000);
    const takeover = p.trackAlarm();
    takeover.play("alarm-urgent", TAKEOVER);
    await p.flush();
    const gainsBefore = FakeAudioContext.gains;

    takeover.lower();
    await p.flush();

    expect(inApp.waiting).toBe(false);
    expect(FakeAudioContext.gains).toBe(gainsBefore);
  });

  it("keeps an alarm that plays again from waiting on itself", async () => {
    const p = await loadPlayer();
    const inApp = p.trackAlarm();
    inApp.play("alarm-high", IN_APP);
    await p.flush();
    inApp.play("alarm-high", IN_APP);
    await p.flush();

    expect(inApp.waiting).toBe(false);
    p.stopAlarmSound();
  });

  it("makes a dropped less urgent alarm wait and brings it back when the urgent one is lowered", async () => {
    const p = await loadPlayer();
    const urgent = p.trackAlarm();
    const warning = p.trackAlarm();
    urgent.play("alarm-urgent", TAKEOVER);
    await p.flush();

    expect(warning.play("chime", { ...WARNING, vibrationPattern: [90] })).toBeNull();
    expect(warning.waiting).toBe(true);
    p.vibrate.mockClear();

    urgent.lower();
    await p.flush();

    expect(warning.waiting).toBe(false);
    expect(p.vibrate).toHaveBeenCalledWith([90]);
  });

  it("brings nothing back over a playback at least as urgent that still holds the channel", async () => {
    const { p, inApp } = await inAppUnderTakeover();
    const banner = p.trackAlarm();
    banner.wait(AlarmUrgency.Warning);
    const gainsBefore = FakeAudioContext.gains;

    banner.lower();
    await p.flush();

    expect(inApp.waiting).toBe(true);
    expect(FakeAudioContext.gains).toBe(gainsBefore);
    p.stopAlarmSound();
  });

  it("does nothing when an alarm that is not up is lowered", async () => {
    const { p, inApp } = await inAppUnderTakeover();
    const never = p.trackAlarm();

    never.lower();

    expect(inApp.waiting).toBe(true);
    p.stopAlarmSound();
  });

  it("says a less urgent alarm is outranked while a more urgent one is up, waiting or not", async () => {
    const p = await loadPlayer();
    const urgent = p.trackAlarm();
    const warning = p.trackAlarm();
    warning.show(AlarmUrgency.Warning);

    expect(p.isOutrankedByAlarm(AlarmUrgency.Warning)).toBe(false);
    urgent.show(AlarmUrgency.Urgent);
    expect(p.isOutrankedByAlarm(AlarmUrgency.Warning)).toBe(true);
    expect(p.isOutrankedByAlarm(AlarmUrgency.Urgent)).toBe(false);
    urgent.wait(AlarmUrgency.Urgent);
    expect(p.isOutrankedByAlarm(AlarmUrgency.Warning)).toBe(true);
    urgent.lower();
    expect(p.isOutrankedByAlarm(AlarmUrgency.Warning)).toBe(false);
  });
});

describe("the custom sound database connection", () => {
  type FakeDb = {
    close: ReturnType<typeof vi.fn>;
    onversionchange?: () => void;
    onclose?: () => void;
    objectStoreNames: { contains: () => boolean };
    transaction: () => unknown;
  };

  const stubIndexedDb = (outcomes: ("open" | "fail")[] = [], transactionFails = false) => {
    const databases: FakeDb[] = [];
    const open = vi.fn(() => {
      const request: {
        result?: FakeDb;
        error?: Error;
        onsuccess?: () => void;
        onerror?: () => void;
      } = {};
      const outcome = outcomes.shift() ?? "open";
      queueMicrotask(() => {
        if (outcome === "fail") {
          request.error = new Error("blocked");
          request.onerror?.();
          return;
        }
        const db: FakeDb = {
          close: vi.fn(),
          objectStoreNames: { contains: () => true },
          transaction: () => {
            if (transactionFails) throw new Error("the connection is closing");
            return {
              set oncomplete(handler: () => void) {
                queueMicrotask(handler);
              },
              objectStore: () => ({
                getAll: () => {
                  const read: { result: unknown[]; onsuccess?: () => void } = {
                    result: [{ id: "a" }],
                  };
                  queueMicrotask(() => read.onsuccess?.());
                  return read;
                },
                delete: () => undefined,
              }),
            };
          },
        };
        databases.push(db);
        request.result = db;
        request.onsuccess?.();
      });
      return request;
    });
    vi.stubGlobal("indexedDB", { open });
    return { open, databases };
  };

  const load = async () => {
    vi.resetModules();
    return import("./alarm-sounds");
  };

  afterEach(() => {
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
  });

  it("opens one connection for a read and a write made together", async () => {
    const idb = stubIndexedDb();
    const sounds = await load();

    await Promise.all([sounds.loadCustomSounds(), sounds.deleteCustomSound("a")]);

    expect(idb.open).toHaveBeenCalledTimes(1);
  });

  it("opens a new connection after the old one reports a version change, closing the old one", async () => {
    const idb = stubIndexedDb();
    const sounds = await load();
    await sounds.loadCustomSounds();
    idb.databases[0].onversionchange?.();

    await sounds.deleteCustomSound("a");

    expect(idb.open).toHaveBeenCalledTimes(2);
    expect(idb.databases[0].close).toHaveBeenCalled();
  });

  it("opens a new connection after the browser closes the old one", async () => {
    const idb = stubIndexedDb();
    const sounds = await load();
    await sounds.loadCustomSounds();
    idb.databases[0].onclose?.();

    await sounds.deleteCustomSound("a");

    expect(idb.open).toHaveBeenCalledTimes(2);
  });

  it("tries again after an open failed", async () => {
    const idb = stubIndexedDb(["open", "fail"]);
    vi.spyOn(console, "error").mockImplementation(() => {});
    const sounds = await load();
    await sounds.loadCustomSounds();
    idb.databases[0].onclose?.();

    await expect(sounds.deleteCustomSound("a")).rejects.toThrow();
    await expect(sounds.deleteCustomSound("a")).resolves.toBe(true);

    expect(idb.open).toHaveBeenCalledTimes(3);
  });

  it("falls back to local storage when a read cannot start its transaction", async () => {
    stubIndexedDb([], true);
    vi.stubGlobal("localStorage", {
      getItem: () =>
        JSON.stringify([{ id: "stored", name: "S", fileName: "s.wav", dataUrl: "data:," }]),
    });
    const sounds = await load();

    const loaded = await sounds.loadCustomSounds();

    expect(loaded.map((sound) => sound.id)).toEqual(["stored"]);
  });
});
