import { flushSync } from "svelte";
import { describe, expect, it, vi } from "vitest";

const checks = new Map<string, (present: boolean) => void>();

vi.mock("./alarm-sounds.js", () => ({
  isSoundOnThisBrowser: (id: string) =>
    new Promise<boolean>((resolve) => {
      checks.set(id, resolve);
    }),
}));

import { trackMissingSounds } from "./missing-sounds.svelte.js";

describe("trackMissingSounds", () => {
  it("drops the answer of a check that a newer check replaced", async () => {
    checks.clear();
    let ids = $state(["a"]);
    let tracked!: ReturnType<typeof trackMissingSounds>;
    const cleanup = $effect.root(() => {
      tracked = trackMissingSounds(() => ids);
    });
    flushSync();
    const olderCheck = checks.get("a")!;

    ids = ["b"];
    flushSync();
    checks.get("b")!(true);
    await vi.waitFor(() => expect(tracked.isMissing("b")).toBe(false));
    olderCheck(false);
    await Promise.resolve();
    await Promise.resolve();

    expect(tracked.isMissing("a")).toBe(false);
    cleanup();
  });

  it("checks again when the version changes", async () => {
    checks.clear();
    let version = $state(0);
    let tracked!: ReturnType<typeof trackMissingSounds>;
    const cleanup = $effect.root(() => {
      tracked = trackMissingSounds(
        () => ["a"],
        () => version
      );
    });
    flushSync();
    checks.get("a")!(true);
    await Promise.resolve();
    await Promise.resolve();
    expect(tracked.isMissing("a")).toBe(false);

    version = 1;
    flushSync();
    checks.get("a")!(false);

    await vi.waitFor(() => expect(tracked.isMissing("a")).toBe(true));
    cleanup();
  });

  it("is missing only for a sound id the last check found missing", async () => {
    checks.clear();
    let tracked!: ReturnType<typeof trackMissingSounds>;
    const cleanup = $effect.root(() => {
      tracked = trackMissingSounds(() => ["a", null, undefined, "a", "b"]);
    });
    flushSync();
    checks.get("a")!(false);
    checks.get("b")!(true);

    await vi.waitFor(() => expect(tracked.isMissing("a")).toBe(true));
    expect(tracked.isMissing("b")).toBe(false);
    expect(tracked.isMissing(null)).toBe(false);
    expect(tracked.isMissing(undefined)).toBe(false);
    cleanup();
  });
});
