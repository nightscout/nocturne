import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { afterHydration } from "./after-hydration";

describe("afterHydration", () => {
  beforeEach(() => void vi.useFakeTimers());
  afterEach(() => void vi.useRealTimers());

  it("runs each piece of work in a task of its own, in the order asked", () => {
    const ran: string[] = [];
    afterHydration(() => ran.push("a"));
    afterHydration(() => ran.push("b"));
    expect(ran).toEqual([]);

    vi.advanceTimersToNextTimer();
    expect(ran).toEqual(["a"]);
    vi.advanceTimersToNextTimer();
    expect(ran).toEqual(["a", "b"]);
  });

  it("leaves out cancelled work and runs the rest", () => {
    const ran: string[] = [];
    const cancel = afterHydration(() => ran.push("a"));
    afterHydration(() => ran.push("b"));
    cancel();

    vi.runAllTimers();
    expect(ran).toEqual(["b"]);
  });

  it("takes work after the queue ran out", () => {
    const ran: string[] = [];
    afterHydration(() => ran.push("a"));
    vi.runAllTimers();
    afterHydration(() => ran.push("b"));

    vi.runAllTimers();
    expect(ran).toEqual(["a", "b"]);
  });

  it("runs the rest when a piece throws", () => {
    const ran: string[] = [];
    afterHydration(() => {
      throw new Error("broken chart");
    });
    afterHydration(() => ran.push("b"));

    expect(() => vi.advanceTimersToNextTimer()).toThrow("broken chart");
    vi.runAllTimers();
    expect(ran).toEqual(["b"]);
  });
});
