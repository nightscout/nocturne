import { describe, expect, it } from "vitest";
import { Direction, GlucoseStatus, type V4SummaryResponse } from "#lib/api/index.js";
import { firstReadingOf } from "./first-reading";

const NOW = Date.UTC(2026, 11, 22, 4, 30);

function summary(current: V4SummaryResponse["current"]): V4SummaryResponse {
  return { current, staleAfterMills: 600_000 } as V4SummaryResponse;
}

describe("firstReadingOf", () => {
  it("keeps the reading with what the server said of it", () => {
    const reading = firstReadingOf(
      summary({
        mills: NOW - 60_000,
        sgv: 104,
        delta: -3,
        direction: Direction.Flat,
        status: GlucoseStatus.InRange,
      }),
      NOW
    );

    expect(reading).toEqual({
      type: "sgv",
      mills: NOW - 60_000,
      sgv: 104,
      direction: Direction.Flat,
      served: { delta: -3, status: GlucoseStatus.InRange, staleAfterMills: 600_000 },
      servedAt: NOW,
    });
  });

  it.each([
    ["no reading", undefined],
    ["a reading with no value", { mills: NOW, sgv: 0 }],
    ["a reading with no time", { mills: 0, sgv: 104 }],
  ])("is null for %s", (_name, current) => {
    expect(firstReadingOf(summary(current as V4SummaryResponse["current"]), NOW)).toBeNull();
  });
});
