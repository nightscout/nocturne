import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from "vitest";

/** An AudioContext whose resume the test controls. */
class FakeAudioContext extends EventTarget {
  static instances: FakeAudioContext[] = [];
  state: string = "suspended";
  resume = vi.fn(async () => {
    this.state = FakeAudioContext.resumesTo;
  });
  static resumesTo = "running";

  constructor() {
    super();
    FakeAudioContext.instances.push(this);
  }

  becomes(state: string) {
    this.state = state;
    this.dispatchEvent(new Event("statechange"));
  }
}

async function load(window: Record<string, unknown>, navigator: Record<string, unknown> = {}) {
  vi.resetModules();
  vi.stubGlobal("window", window);
  vi.stubGlobal("navigator", navigator);
  return import("./alarm-sounds");
}

// The first transform of the module is slow on a busy machine; done once, before any test's clock.
beforeAll(async () => {
  await import("./alarm-sounds");
}, 30_000);

beforeEach(() => {
  FakeAudioContext.instances = [];
  FakeAudioContext.resumesTo = "running";
});

afterEach(() => {
  vi.unstubAllGlobals();
  vi.useRealTimers();
});

describe("unlockAlarmAudio", () => {
  it("starts the page's audio and says it runs", async () => {
    const { unlockAlarmAudio } = await load({ AudioContext: FakeAudioContext });

    expect(await unlockAlarmAudio()).toBe(true);
    expect(FakeAudioContext.instances[0].resume).toHaveBeenCalledOnce();
  });

  it("uses the prefixed AudioContext of an older Safari", async () => {
    const { unlockAlarmAudio } = await load({ webkitAudioContext: FakeAudioContext });

    expect(await unlockAlarmAudio()).toBe(true);
  });

  it("says no audio on a browser without Web Audio", async () => {
    const { unlockAlarmAudio } = await load({});

    expect(await unlockAlarmAudio()).toBe(false);
  });

  it("resumes an interrupted context, not only a suspended one", async () => {
    const { unlockAlarmAudio } = await load({ AudioContext: FakeAudioContext });
    await unlockAlarmAudio();
    FakeAudioContext.instances[0].state = "interrupted";

    expect(await unlockAlarmAudio()).toBe(true);
    expect(FakeAudioContext.instances[0].resume).toHaveBeenCalledTimes(2);
  });

  it("gives up on a resume that never settles, and says the audio does not run", async () => {
    vi.useFakeTimers();
    const { unlockAlarmAudio, watchAlarmAudio } = await load({ AudioContext: FakeAudioContext });
    watchAlarmAudio(() => {});
    FakeAudioContext.instances[0].resume.mockImplementation(() => new Promise<void>(() => {}));

    const result = unlockAlarmAudio();
    await vi.advanceTimersByTimeAsync(3000);

    expect(await result).toBe(false);
  });

  it("asks iOS to play through the silent switch", async () => {
    const audioSession = { type: "auto" };
    const { unlockAlarmAudio } = await load({ AudioContext: FakeAudioContext }, { audioSession });

    await unlockAlarmAudio();

    expect(audioSession.type).toBe("playback");
  });
});

describe("watchAlarmAudio", () => {
  it("says each time the browser starts or stops the page's audio, until it is stopped", async () => {
    const { unlockAlarmAudio, watchAlarmAudio } = await load({ AudioContext: FakeAudioContext });
    await unlockAlarmAudio();
    const changes: boolean[] = [];
    const stop = watchAlarmAudio((running) => changes.push(running));
    const ctx = FakeAudioContext.instances[0];

    ctx.becomes("interrupted");
    ctx.becomes("running");
    stop();
    ctx.becomes("suspended");

    expect(changes).toEqual([false, true]);
  });

  it("watches nothing on a browser without Web Audio", async () => {
    const { watchAlarmAudio } = await load({});

    expect(() => watchAlarmAudio(() => {})()).not.toThrow();
  });
});
