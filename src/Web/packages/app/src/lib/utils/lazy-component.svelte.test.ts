import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { flushSync } from "svelte";
import { lazyComponent, type LazyComponentOptions } from "./lazy-component.svelte";

const Stub = (() => {}) as never;

function setup(loader: () => Promise<{ default: never }>, options?: LazyComponentOptions) {
  let lazy!: ReturnType<typeof lazyComponent<never>>;
  const cleanup = $effect.root(() => {
    lazy = lazyComponent(loader, options);
  });
  flushSync();
  return {
    lazy,
    cleanup,
    setOpen(value: boolean) {
      lazy.open = value;
      flushSync();
    },
  };
}

describe("lazyComponent", () => {
  it("does not import until opened", () => {
    const loader = vi.fn(() => Promise.resolve({ default: Stub }));
    const { lazy, cleanup } = setup(loader);
    expect(loader).not.toHaveBeenCalled();
    expect(lazy.component).toBeNull();
    cleanup();
  });

  it("imports once on first open and exposes the component", async () => {
    const loader = vi.fn(() => Promise.resolve({ default: Stub }));
    const { lazy, cleanup, setOpen } = setup(loader);
    setOpen(true);
    await vi.waitFor(() => expect(lazy.component).toBe(Stub));
    expect(lazy.open).toBe(true);
    expect(loader).toHaveBeenCalledTimes(1);
    cleanup();
  });

  it("stays loaded and is not re-imported when reopened", async () => {
    const loader = vi.fn(() => Promise.resolve({ default: Stub }));
    const { lazy, cleanup, setOpen } = setup(loader);
    setOpen(true);
    await vi.waitFor(() => expect(lazy.component).toBe(Stub));
    setOpen(false);
    setOpen(true);
    expect(lazy.component).toBe(Stub);
    expect(loader).toHaveBeenCalledTimes(1);
    cleanup();
  });

  it("requests once while the import is in flight", async () => {
    let resolve!: (m: { default: never }) => void;
    const loader = vi.fn(() => new Promise<{ default: never }>((r) => (resolve = r)));
    const { lazy, cleanup, setOpen } = setup(loader);
    setOpen(true);
    setOpen(false);
    setOpen(true);
    expect(loader).toHaveBeenCalledTimes(1);
    resolve({ default: Stub });
    await vi.waitFor(() => expect(lazy.component).toBe(Stub));
    cleanup();
  });

  describe("after a rejected import", () => {
    const failure = new Error("chunk failed");
    let error: ReturnType<typeof vi.spyOn>;

    beforeEach(() => {
      vi.useFakeTimers();
      error = vi.spyOn(console, "error").mockImplementation(() => {});
    });

    afterEach(() => {
      error.mockRestore();
      vi.useRealTimers();
    });

    async function advance(ms: number) {
      await vi.advanceTimersByTimeAsync(ms);
      flushSync();
    }

    it("retries after 1 s, 2 s and 4 s while still open, then loads once one succeeds", async () => {
      const loader = vi
        .fn<() => Promise<{ default: never }>>()
        .mockRejectedValueOnce(failure)
        .mockRejectedValueOnce(failure)
        .mockRejectedValueOnce(failure)
        .mockResolvedValue({ default: Stub });
      const { lazy, cleanup, setOpen } = setup(loader);
      setOpen(true);
      await advance(0);
      expect(loader).toHaveBeenCalledTimes(1);
      await advance(999);
      expect(loader).toHaveBeenCalledTimes(1);
      await advance(1);
      expect(loader).toHaveBeenCalledTimes(2);
      await advance(1999);
      expect(loader).toHaveBeenCalledTimes(2);
      await advance(1);
      expect(loader).toHaveBeenCalledTimes(3);
      await advance(3999);
      expect(loader).toHaveBeenCalledTimes(3);
      await advance(1);
      expect(loader).toHaveBeenCalledTimes(4);
      expect(lazy.component).toBe(Stub);
      expect(lazy.open).toBe(true);
      await advance(60_000);
      expect(loader).toHaveBeenCalledTimes(4);
      cleanup();
    });

    it("drops open to false after the last retry fails, and a later open starts a fresh round", async () => {
      const loader = vi.fn<() => Promise<{ default: never }>>().mockRejectedValue(failure);
      const { lazy, cleanup, setOpen } = setup(loader);
      setOpen(true);
      await advance(1000 + 2000 + 4000 - 1);
      expect(loader).toHaveBeenCalledTimes(3);
      expect(lazy.open).toBe(true);
      await advance(1);
      expect(loader).toHaveBeenCalledTimes(4);
      expect(lazy.open).toBe(false);
      expect(lazy.component).toBeNull();
      expect(error).toHaveBeenCalledTimes(4);
      await advance(60_000);
      expect(loader).toHaveBeenCalledTimes(4);

      loader.mockResolvedValue({ default: Stub });
      setOpen(true);
      await advance(0);
      expect(loader).toHaveBeenCalledTimes(5);
      expect(lazy.component).toBe(Stub);
      cleanup();
    });

    it("tells its owner once, after open has dropped, when the last retry fails", async () => {
      const loader = vi.fn<() => Promise<{ default: never }>>().mockRejectedValue(failure);
      let openWhenTold: boolean | undefined;
      const onGiveUp = vi.fn(() => (openWhenTold = lazy.open));
      const { lazy, cleanup, setOpen } = setup(loader, { onGiveUp });
      setOpen(true);
      await advance(1000 + 2000 + 4000 - 1);
      expect(onGiveUp).not.toHaveBeenCalled();
      await advance(1);
      expect(onGiveUp).toHaveBeenCalledOnce();
      expect(openWhenTold).toBe(false);
      await advance(60_000);
      expect(onGiveUp).toHaveBeenCalledOnce();
      cleanup();
    });

    it("does not tell its owner of a failure that is retried or abandoned", async () => {
      const loader = vi
        .fn<() => Promise<{ default: never }>>()
        .mockRejectedValueOnce(failure)
        .mockResolvedValue({ default: Stub });
      const onGiveUp = vi.fn();
      const { cleanup, setOpen } = setup(loader, { onGiveUp });
      setOpen(true);
      await advance(1000);
      setOpen(false);
      await advance(60_000);
      expect(onGiveUp).not.toHaveBeenCalled();
      cleanup();
    });

    it("cancels the pending retry when closed, and starts the delays again on reopening", async () => {
      const loader = vi
        .fn<() => Promise<{ default: never }>>()
        .mockRejectedValueOnce(failure)
        .mockRejectedValueOnce(failure)
        .mockResolvedValue({ default: Stub });
      const { lazy, cleanup, setOpen } = setup(loader);
      setOpen(true);
      await advance(0);
      setOpen(false);
      await advance(60_000);
      expect(loader).toHaveBeenCalledTimes(1);
      expect(lazy.component).toBeNull();

      setOpen(true);
      await advance(0);
      expect(loader).toHaveBeenCalledTimes(2);
      await advance(999);
      expect(loader).toHaveBeenCalledTimes(2);
      await advance(1);
      expect(loader).toHaveBeenCalledTimes(3);
      expect(lazy.component).toBe(Stub);
      cleanup();
    });

    it("starts a fresh round when closed and reopened before the next flush", async () => {
      const loader = vi
        .fn<() => Promise<{ default: never }>>()
        .mockRejectedValueOnce(failure)
        .mockRejectedValueOnce(failure)
        .mockResolvedValue({ default: Stub });
      const { lazy, cleanup } = setup(loader);
      lazy.open = true;
      flushSync();
      await advance(500);
      expect(loader).toHaveBeenCalledTimes(1);

      lazy.open = false;
      lazy.open = true;
      flushSync();
      await advance(0);
      expect(loader).toHaveBeenCalledTimes(2);
      await advance(999);
      expect(loader).toHaveBeenCalledTimes(2);
      await advance(1);
      expect(loader).toHaveBeenCalledTimes(3);
      expect(lazy.component).toBe(Stub);
      cleanup();
    });

    it("does not retry an import that fails after the owner closed it", async () => {
      let reject!: (e: unknown) => void;
      const loader = vi.fn(() => new Promise<{ default: never }>((_, r) => (reject = r)));
      const { cleanup, setOpen } = setup(loader);
      setOpen(true);
      setOpen(false);
      reject(failure);
      await advance(60_000);
      expect(loader).toHaveBeenCalledTimes(1);
      cleanup();
    });

    it("cancels the pending retry when the owner is destroyed", async () => {
      const loader = vi.fn<() => Promise<{ default: never }>>().mockRejectedValue(failure);
      const { cleanup, setOpen } = setup(loader);
      setOpen(true);
      await advance(0);
      expect(vi.getTimerCount()).toBe(1);
      cleanup();
      expect(vi.getTimerCount()).toBe(0);
      await advance(60_000);
      expect(loader).toHaveBeenCalledTimes(1);
    });
  });

  it("neither stores nor logs an import that settles after the owner is destroyed", async () => {
    const error = vi.spyOn(console, "error").mockImplementation(() => {});
    let resolve!: (m: { default: never }) => void;
    let reject!: (e: unknown) => void;
    const resolving = setup(() => new Promise((r) => (resolve = r)));
    const rejecting = setup(() => new Promise((_, r) => (reject = r)));
    resolving.setOpen(true);
    rejecting.setOpen(true);
    resolving.cleanup();
    rejecting.cleanup();
    resolve({ default: Stub });
    reject(new Error("chunk failed"));
    await new Promise((r) => setTimeout(r, 0));
    expect(resolving.lazy.component).toBeNull();
    expect(rejecting.lazy.open).toBe(true);
    expect(error).not.toHaveBeenCalled();
    error.mockRestore();
  });
});
