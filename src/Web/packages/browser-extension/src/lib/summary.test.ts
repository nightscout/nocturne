import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { V4SummaryResponse } from "@nocturne/api-client";
import { serverTime } from "@nocturne/app/stores/server-clock.svelte";
import { readingWithValue, readSummary } from "./summary";

const MINUTE = 60_000;
const SERVED = Date.UTC(2026, 5, 14, 9, 30, 0);

type Summaries = Parameters<typeof readSummary>[0];

const answering = (answer: () => V4SummaryResponse) =>
  ({ summary: { getSummary: async () => answer() } }) as unknown as Summaries;

describe("readSummary", () => {
  beforeEach(() => vi.useFakeTimers({ toFake: ["Date"] }));
  afterEach(() => vi.useRealTimers());

  it.each([-10, 0, 15])("gives the site's time on a device %d minutes ahead", async (ahead) => {
    vi.setSystemTime(SERVED + ahead * MINUTE);

    await readSummary(answering(() => ({ serverMills: SERVED })));

    expect(serverTime(Date.now())).toBe(SERVED);
    vi.setSystemTime(SERVED + (ahead + 3) * MINUTE);
    expect(serverTime(Date.now())).toBe(SERVED + 3 * MINUTE);
  });
});

describe("readingWithValue", () => {
  it.each([undefined, 0, -1])("has no reading for a value of %s", (sgv) => {
    expect(readingWithValue({ current: { sgv, mills: 1 } })).toBeUndefined();
  });

  it("has no reading without a time, or with no current reading", () => {
    expect(readingWithValue({ current: { sgv: 120 } })).toBeUndefined();
    expect(readingWithValue({})).toBeUndefined();
  });

  it("gives a reading with a value", () => {
    expect(readingWithValue({ current: { sgv: 120, mills: 1 } })).toEqual({ sgv: 120, mills: 1 });
  });
});
