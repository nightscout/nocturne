import { afterEach, describe, expect, it, vi } from "vitest";
import {
  asCanonicalCustomSound,
  resolveCustomSoundType,
  CustomSoundRejectedError,
  MAX_CUSTOM_SOUND_SIZE_MB,
  type CustomSoundRejection,
} from "./alarm-sounds";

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
    expect(rejectionOf(fileOf("video/mp4", 1024, "clip.mp4"))).toBe(
      "unsupported-type"
    );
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
  ])(
    "re-types %j named %s as %s, keeping its bytes",
    async (type, name, expected) => {
      const file = new File([new Uint8Array([1, 2, 3])], name, { type });
      const audio = asCanonicalCustomSound(file);
      expect(audio.type).toBe(expected);
      expect(new Uint8Array(await audio.arrayBuffer())).toEqual(
        new Uint8Array([1, 2, 3])
      );
    }
  );
});

class FakeAudioContext {
  static oscillators = 0;
  static gains = 0;
  static resumeGate: Promise<void> | undefined;
  get state() {
    return FakeAudioContext.resumeGate ? "suspended" : "running";
  }
  currentTime = 0;
  destination = {};
  resume = async () => {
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

const CUSTOM = "data:audio/wav;base64,AAAA";

async function loadPlayer() {
  FakeAudio.instances = [];
  FakeAudioContext.resumeGate = undefined;
  const vibrate = vi.fn((_pattern: VibratePattern) => true);
  const locks: {
    release: ReturnType<typeof vi.fn>;
    addEventListener: () => void;
  }[] = [];
  const gate: { request?: Promise<void>; release?: Promise<void> } = {};
  vi.resetModules();
  vi.useFakeTimers();
  vi.stubGlobal("window", { AudioContext: FakeAudioContext });
  vi.stubGlobal("Audio", FakeAudio);
  vi.stubGlobal("navigator", {
    vibrate,
    wakeLock: {
      request: async () => {
        await gate.request;
        const lock = {
          release: vi.fn(async () => {
            await gate.release;
          }),
          addEventListener() {},
        };
        locks.push(lock);
        return lock;
      },
    },
  });
  const player = await import("./alarm-sounds");
  const flush = () => vi.advanceTimersByTimeAsync(10);
  const stoppedVibration = () =>
    vibrate.mock.calls.some(([pattern]) => pattern === 0);
  return { ...player, vibrate, locks, gate, flush, stoppedVibration };
}

describe("playback ownership of the wake lock and vibration", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    vi.useRealTimers();
  });

  it("leaves a built-in alarm's wake lock and vibration alone when a preview it stopped ends", async () => {
    const p = await loadPlayer();
    void p.playCustomSound(CUSTOM);
    await p.flush();
    const preview = FakeAudio.instances[FakeAudio.instances.length - 1];
    void p.playAlarmSound("alarm-urgent", { minDurationSeconds: 60 });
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
    void p.playAlarmSound("alarm-urgent");
    await p.flush();
    void p.playAlarmSound("alarm-urgent", { minDurationSeconds: 60 });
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
    void p.playAlarmSound("alarm-urgent", { minDurationSeconds: 60 });
    await p.flush();
    void p.playAlarmSound("alarm-urgent");
    await vi.advanceTimersByTimeAsync(10_000);
    const afterNewerEnded = FakeAudioContext.oscillators;

    await vi.advanceTimersByTimeAsync(10_000);

    expect(FakeAudioContext.oscillators).toBe(afterNewerEnded);
  });

  it("starts nothing and takes no wake lock for a playback a newer one superseded while its wake lock request was pending", async () => {
    const p = await loadPlayer();
    let grant!: () => void;
    p.gate.request = new Promise<void>((resolve) => (grant = resolve));
    void p.playAlarmSound("alarm-urgent");
    await p.flush();
    p.gate.request = undefined;
    void p.playAlarmSound("alarm-urgent", { minDurationSeconds: 60 });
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
    FakeAudioContext.resumeGate = new Promise<void>(
      (resolve) => (resumed = resolve)
    );
    const older = p.playAlarmSound("alarm-urgent", { preventSleep: false });
    await p.flush();
    FakeAudioContext.resumeGate = undefined;
    void p.playAlarmSound("alarm-urgent", {
      preventSleep: false,
      minDurationSeconds: 60,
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
        JSON.stringify([
          { id: "custom-a", name: "A", fileName: "a.wav", dataUrl: CUSTOM },
        ]),
    });
    const older = p.playCustomSound("custom-a");
    await p.flush();
    void p.playAlarmSound("alarm-urgent", { minDurationSeconds: 60 });
    await p.flush();
    expect(p.locks).toHaveLength(1);

    opening[0].onerror?.();
    await older;

    expect(p.locks).toHaveLength(1);
    expect(FakeAudio.instances).toHaveLength(0);
  });

  it("makes no sound for a custom playback a newer one superseded while its wake lock request was pending", async () => {
    const p = await loadPlayer();
    let grant!: () => void;
    p.gate.request = new Promise<void>((resolve) => (grant = resolve));
    const older = p.playCustomSound(CUSTOM);
    await p.flush();
    p.gate.request = undefined;
    void p.playAlarmSound("alarm-urgent", { minDurationSeconds: 60 });
    await p.flush();
    const newerLock = p.locks[p.locks.length - 1];

    grant();
    await older;

    expect(FakeAudio.instances).toHaveLength(0);
    const staleLock = p.locks.find((lock) => lock !== newerLock);
    expect(staleLock?.release).toHaveBeenCalled();
    expect(newerLock.release).not.toHaveBeenCalled();
  });

  it("releases the newer playback's wake lock when it ends, though the older lock's release settles after the newer lock is held", async () => {
    const p = await loadPlayer();
    void p.playAlarmSound("alarm-urgent");
    await p.flush();
    let settle!: () => void;
    p.gate.release = new Promise<void>((resolve) => (settle = resolve));
    void p.playAlarmSound("alarm-urgent", { minDurationSeconds: 5 });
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
    void p.playAlarmSound("alarm-urgent");
    await p.flush();
    const lock = p.locks[p.locks.length - 1];

    await vi.advanceTimersByTimeAsync(5_000);

    expect(p.stoppedVibration()).toBe(true);
    expect(lock.release).toHaveBeenCalled();
  });

  it("releases the wake lock and stops the vibration when the current custom sound ends", async () => {
    const p = await loadPlayer();
    void p.playCustomSound(CUSTOM);
    await p.flush();
    const lock = p.locks[p.locks.length - 1];

    FakeAudio.instances[FakeAudio.instances.length - 1].onended?.();
    await p.flush();

    expect(p.stoppedVibration()).toBe(true);
    expect(lock.release).toHaveBeenCalled();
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

  const stubIndexedDb = (
    outcomes: ("open" | "fail")[] = [],
    transactionFails = false
  ) => {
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

    await Promise.all([
      sounds.loadCustomSounds(),
      sounds.deleteCustomSound("a"),
    ]);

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
        JSON.stringify([
          { id: "stored", name: "S", fileName: "s.wav", dataUrl: "data:," },
        ]),
    });
    const sounds = await load();

    const loaded = await sounds.loadCustomSounds();

    expect(loaded.map((sound) => sound.id)).toEqual(["stored"]);
  });
});
