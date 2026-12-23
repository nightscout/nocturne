import { flushSync } from "svelte";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { createMessageState, type MessageState } from "./message-state.svelte";

const roots: Array<() => void> = [];

function createHarness(clearAfterMs: number): MessageState {
  let state!: MessageState;
  roots.push(
    $effect.root(() => {
      state = createMessageState({ clearAfterMs });
    })
  );
  flushSync();
  return state;
}

beforeEach(() => {
  vi.useFakeTimers();
});

afterEach(() => {
  while (roots.length) roots.pop()!();
  vi.useRealTimers();
});

describe("createMessageState", () => {
  it("holds no message at first", () => {
    expect(createHarness(3000).current).toBeNull();
  });

  it("clears a success after the delay", () => {
    const state = createHarness(3000);

    state.success("Saved.", { wash: true });

    expect(state.current).toEqual({ kind: "success", text: "Saved.", wash: true });
    vi.advanceTimersByTime(2999);
    expect(state.current).not.toBeNull();
    vi.advanceTimersByTime(1);
    expect(state.current).toBeNull();
  });

  it("carries the wash and icon of a success", () => {
    const state = createHarness(3000);
    const icon = { name: "icon" } as never;

    state.success("Added.", { wash: false, icon });

    expect(state.current).toEqual({ kind: "success", text: "Added.", wash: false, icon });
  });

  it("does not let an earlier success's timer clear a newer success", () => {
    const state = createHarness(3000);

    state.success("First.", { wash: true });
    vi.advanceTimersByTime(2000);
    state.success("Second.", { wash: true });

    vi.advanceTimersByTime(2000);
    expect(state.current?.text).toBe("Second.");
    vi.advanceTimersByTime(1000);
    expect(state.current).toBeNull();
  });

  it("does not let an earlier success's timer clear a newer error", () => {
    const state = createHarness(3000);

    state.success("Saved.", { wash: true });
    vi.advanceTimersByTime(2000);
    state.error("Failed.");

    vi.advanceTimersByTime(60_000);
    expect(state.current).toEqual({ kind: "error", text: "Failed." });
  });

  it("keeps an error until it is replaced", () => {
    const state = createHarness(3000);

    state.error("Failed.");
    vi.advanceTimersByTime(60_000);
    expect(state.current).toEqual({ kind: "error", text: "Failed." });

    state.error("Failed again.");
    vi.advanceTimersByTime(60_000);
    expect(state.current?.text).toBe("Failed again.");
  });

  it("keeps a neutral message until it is replaced", () => {
    const state = createHarness(3000);

    state.neutral("Nothing changed.");
    vi.advanceTimersByTime(60_000);
    expect(state.current).toEqual({ kind: "neutral", text: "Nothing changed." });
  });

  it("does not let an earlier success's timer clear a newer neutral message", () => {
    const state = createHarness(3000);

    state.success("Saved.", { wash: true });
    vi.advanceTimersByTime(2000);
    state.neutral("Nothing changed.");

    vi.advanceTimersByTime(60_000);
    expect(state.current).toEqual({ kind: "neutral", text: "Nothing changed." });
  });

  it("starts the clear when a success replaces an error", () => {
    const state = createHarness(3000);

    state.error("Failed.");
    vi.advanceTimersByTime(10_000);
    state.success("Saved.", { wash: true });

    expect(state.current?.kind).toBe("success");
    vi.advanceTimersByTime(3000);
    expect(state.current).toBeNull();
  });

  it("clears an error and drops a pending clear on request", () => {
    const state = createHarness(3000);

    state.error("Failed.");
    state.clear();
    expect(state.current).toBeNull();

    state.success("Saved.", { wash: true });
    state.clear();
    state.error("Failed.");
    vi.advanceTimersByTime(60_000);
    expect(state.current?.text).toBe("Failed.");
  });

  it("fires nothing once the owner is destroyed", () => {
    const state = createHarness(3000);

    state.success("Saved.", { wash: true });
    roots.pop()!();

    vi.advanceTimersByTime(10_000);
    expect(state.current?.text).toBe("Saved.");
  });
});
