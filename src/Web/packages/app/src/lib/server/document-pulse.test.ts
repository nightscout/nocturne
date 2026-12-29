import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { ARRIVAL_LIMIT_MS } from "#lib/utils/served-with-document.js";
import { BEAT_MS, pulseUntil } from "./document-pulse";

const PENDING = "pending";
/** What the promise holds by now. */
const now = <T>(promise: Promise<T>) =>
  Promise.race([promise, vi.advanceTimersByTimeAsync(0).then(() => PENDING)]);

beforeEach(() => vi.useFakeTimers());
afterEach(() => vi.useRealTimers());

it("beats until every answer has settled, a failed one too, and then ends at once", async () => {
  let fail!: (reason: Error) => void;
  const slow = new Promise((_, reject) => (fail = reject));
  const pulse = pulseUntil([Promise.resolve(1), slow]);

  expect(await now(pulse.next)).toBe(PENDING);
  await vi.advanceTimersByTimeAsync(BEAT_MS);
  const first = await pulse.next;
  expect(first).not.toBeNull();
  await vi.advanceTimersByTimeAsync(BEAT_MS);
  const second = await first!.next;
  expect(await now(second!.next)).toBe(PENDING);

  fail(new Error("down"));

  expect(await now(second!.next)).toBeNull();
  expect(vi.getTimerCount()).toBe(0);
});

it("can lose a beat before a page gives up", () => {
  expect(BEAT_MS * 2).toBeLessThan(ARRIVAL_LIMIT_MS);
});
