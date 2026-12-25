import { afterEach, beforeEach, describe, expect, it, vi, type Mock } from "vitest";
import {
  ARRIVAL_LIMIT_MS,
  arrivesWithDocument,
  isNewDocument,
  type DocumentPulse,
} from "./served-with-document";
import { openDocument, silentPulse } from "#lib/test-utils/document-pulse.js";

const NOW = Date.UTC(2026, 5, 14, 9, 30, 0);

beforeEach(() => {
  vi.useFakeTimers();
  vi.setSystemTime(NOW);
});
afterEach(() => vi.useRealTimers());

describe("isNewDocument", () => {
  it.each([
    ["just rendered", NOW - 1_000, true],
    ["from yesterday", NOW - 86_400_000, false],
    ["dated ahead of this device", NOW + 120_000, false],
    ["with no date", undefined, false],
  ])("judges a document %s", (_name, servedAt, expected) => {
    expect(isNewDocument(servedAt)).toBe(expected);
  });
});

describe("arrivesWithDocument", () => {
  const never = new Promise<never>(() => {});

  it("gives the value and leaves no timer", async () => {
    await expect(arrivesWithDocument(Promise.resolve(1), null)).resolves.toBe(1);
    expect(vi.getTimerCount()).toBe(0);
  });

  it("gives null for a value that fails", async () => {
    await expect(arrivesWithDocument(Promise.reject(new Error("cut")), null)).resolves.toBeNull();
  });

  it.each<[string, DocumentPulse | null]>([
    ["with no pulse", null],
    ["with a pulse that never beat", silentPulse],
  ])("gives null when the value never comes, %s", async (_name, pulse) => {
    const settled = vi.fn();
    void arrivesWithDocument(never, pulse).then(settled);

    await vi.advanceTimersByTimeAsync(ARRIVAL_LIMIT_MS - 1);
    expect(settled).not.toHaveBeenCalled();
    await vi.advanceTimersByTimeAsync(1);

    expect(settled).toHaveBeenCalledExactlyOnceWith(null);
  });

  describe("while the document beats", () => {
    let open: ReturnType<typeof openDocument>;
    let settled: Mock<(value: string | null) => void>;
    let arrive: (value: string) => void;
    beforeEach(() => {
      open = openDocument();
      settled = vi.fn();
      const value = new Promise<string>((resolve) => (arrive = resolve));
      void arrivesWithDocument(value, open.pulse).then(settled);
    });

    it("waits for a value that takes longer than the limit", async () => {
      await open.outlastLimit();
      expect(settled).not.toHaveBeenCalled();

      arrive("late");
      await vi.advanceTimersByTimeAsync(0);

      expect(settled).toHaveBeenCalledExactlyOnceWith("late");
      expect(vi.getTimerCount()).toBe(0);
    });

    it("gives null once the beats stop, as when the connection is cut", async () => {
      await open.outlastLimit();
      await vi.advanceTimersByTimeAsync(ARRIVAL_LIMIT_MS - 1);
      expect(settled).not.toHaveBeenCalled();

      await vi.advanceTimersByTimeAsync(1);

      expect(settled).toHaveBeenCalledExactlyOnceWith(null);
    });
  });
});
