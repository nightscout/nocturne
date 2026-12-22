import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { ARRIVAL_LIMIT_MS, arrivesWithDocument, isNewDocument } from "./served-with-document";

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
  it("gives the value and leaves no timer", async () => {
    await expect(arrivesWithDocument(Promise.resolve(1))).resolves.toBe(1);
    expect(vi.getTimerCount()).toBe(0);
  });

  it("gives null for a value that fails", async () => {
    await expect(arrivesWithDocument(Promise.reject(new Error("cut")))).resolves.toBeNull();
  });

  it("gives null when the value never comes", async () => {
    const arrival = arrivesWithDocument(new Promise(() => {}));
    await vi.advanceTimersByTimeAsync(ARRIVAL_LIMIT_MS);

    await expect(arrival).resolves.toBeNull();
  });
});
