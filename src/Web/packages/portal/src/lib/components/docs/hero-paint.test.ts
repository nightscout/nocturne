import { describe, expect, it, vi } from "vitest";
import { heroPaintWhenDue, type HeroPaintOptions } from "./hero-paint";

const element = {} as Element;

function coldEngine() {
  let warmed!: (value: boolean) => void;
  const engine = {
    ready: false,
    booting: null as Promise<void> | null,
    warmWhenIdle: vi.fn(() => new Promise<boolean>((resolve) => (warmed = resolve))),
    whenNotBooting: vi.fn(() => Promise.resolve()),
  };
  return {
    engine: engine as unknown as HeroPaintOptions["engine"],
    warm: engine.warmWhenIdle,
    finishWarm: (gpu = true) => warmed(gpu),
  };
}

function viewport() {
  let seen: (() => void) | undefined;
  const stop = vi.fn();
  return {
    whenSeen: (_: Element, callback: () => void) => {
      seen = callback;
      return stop;
    },
    scrollIntoView: () => seen?.(),
    stop,
  };
}

const settle = () => new Promise((resolve) => setTimeout(resolve, 0));

describe("heroPaintWhenDue", () => {
  it("waits for the hero to be seen, then for the engine, before it mounts", async () => {
    const { engine, warm, finishWarm } = coldEngine();
    const view = viewport();
    const due = vi.fn();
    heroPaintWhenDue(element, due, { engine, reducedMotion: false, whenSeen: view.whenSeen });

    await settle();
    expect(warm).not.toHaveBeenCalled();
    expect(due).not.toHaveBeenCalled();

    view.scrollIntoView();
    expect(warm).toHaveBeenCalledTimes(1);
    await settle();
    expect(view.stop).toHaveBeenCalled();
    expect(due).not.toHaveBeenCalled();

    finishWarm();
    await settle();
    expect(due).toHaveBeenCalledTimes(1);
  });

  it("mounts where there is no GPU, so the artwork draws its baked fallback", async () => {
    const { engine, finishWarm } = coldEngine();
    const view = viewport();
    const due = vi.fn();
    heroPaintWhenDue(element, due, { engine, reducedMotion: false, whenSeen: view.whenSeen });
    view.scrollIntoView();
    finishWarm(false);
    await settle();
    expect(due).toHaveBeenCalledTimes(1);
  });

  it("warms once however often the hero is seen", () => {
    const { engine, warm } = coldEngine();
    const view = viewport();
    heroPaintWhenDue(element, vi.fn(), { engine, reducedMotion: false, whenSeen: view.whenSeen });
    view.scrollIntoView();
    view.scrollIntoView();
    expect(warm).toHaveBeenCalledTimes(1);
  });

  it("does not mount a hero that was cancelled during the warm-up", async () => {
    const { engine, finishWarm } = coldEngine();
    const view = viewport();
    const due = vi.fn();
    const cancel = heroPaintWhenDue(element, due, {
      engine,
      reducedMotion: false,
      whenSeen: view.whenSeen,
    });
    view.scrollIntoView();
    cancel();
    finishWarm();
    await settle();
    expect(due).not.toHaveBeenCalled();
  });

  it("mounts at once under reduced motion, without warming the engine", () => {
    const { engine, warm } = coldEngine();
    const due = vi.fn();
    heroPaintWhenDue(element, due, { engine, reducedMotion: true, whenSeen: viewport().whenSeen });
    expect(due).toHaveBeenCalledTimes(1);
    expect(warm).not.toHaveBeenCalled();
  });

  it("mounts at once on an engine that is already up", () => {
    const engine = { ready: true, booting: null, warmWhenIdle: vi.fn(), whenNotBooting: vi.fn() };
    const due = vi.fn();
    heroPaintWhenDue(element, due, {
      engine: engine as unknown as HeroPaintOptions["engine"],
      reducedMotion: false,
      whenSeen: viewport().whenSeen,
    });
    expect(due).toHaveBeenCalledTimes(1);
    expect(engine.warmWhenIdle).not.toHaveBeenCalled();
  });
});
