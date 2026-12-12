import { flushSync } from "svelte";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { createMessageTimer, type MessageTimer } from "./message-timer.svelte";

const roots: Array<() => void> = [];

function createHarness(ms: number, clear: () => void): MessageTimer {
  let timer!: MessageTimer;
  roots.push(
    $effect.root(() => {
      timer = createMessageTimer(ms, clear);
    })
  );
  flushSync();
  return timer;
}

beforeEach(() => {
  vi.useFakeTimers();
});

afterEach(() => {
  while (roots.length) roots.pop()!();
  vi.useRealTimers();
});

describe("createMessageTimer", () => {
  it("clears after the delay", () => {
    const clear = vi.fn();
    const timer = createHarness(3000, clear);

    timer.restart();

    vi.advanceTimersByTime(2999);
    expect(clear).not.toHaveBeenCalled();
    vi.advanceTimersByTime(1);
    expect(clear).toHaveBeenCalledOnce();
  });

  it("does not let an earlier message's timer clear a newer message", () => {
    const clear = vi.fn();
    const timer = createHarness(3000, clear);

    timer.restart();
    vi.advanceTimersByTime(2000);
    timer.restart();

    vi.advanceTimersByTime(1000);
    expect(clear).not.toHaveBeenCalled();
    vi.advanceTimersByTime(2000);
    expect(clear).toHaveBeenCalledOnce();
  });

  it("drops the pending timer when cancelled", () => {
    const clear = vi.fn();
    const timer = createHarness(3000, clear);

    timer.restart();
    timer.cancel();

    vi.advanceTimersByTime(10_000);
    expect(clear).not.toHaveBeenCalled();
  });

  it("fires nothing once the owner is destroyed", () => {
    const clear = vi.fn();
    const timer = createHarness(3000, clear);

    timer.restart();
    roots.pop()!();

    vi.advanceTimersByTime(10_000);
    expect(clear).not.toHaveBeenCalled();
  });
});
