import { describe, expect, it } from "vitest";
import {
  Direction,
  GlucoseStatus,
  SensorRangeSide,
  type V4SummaryResponse,
} from "#lib/api/index.js";
import { firstReadingOf, heldReadingOf } from "./first-reading";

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
      })
    );

    expect(reading).toEqual({
      type: "sgv",
      mills: NOW - 60_000,
      sgv: 104,
      direction: Direction.Flat,
      served: { delta: -3, status: GlucoseStatus.InRange, staleAfterMills: 600_000 },
    });
  });

  it("keeps the side of the sensor's range the reading was past", () => {
    expect(
      firstReadingOf(summary({ mills: NOW, sgv: 401, outsideSensorRange: SensorRangeSide.Above }))
        ?.outsideSensorRange
    ).toBe("Above");
  });

  it.each([
    ["no reading", undefined],
    ["a reading with no value", { mills: NOW, sgv: 0 }],
    ["a reading with no time", { mills: 0, sgv: 104 }],
  ])("is null for %s", (_name, current) => {
    expect(firstReadingOf(summary(current as V4SummaryResponse["current"]))).toBeNull();
  });
});

describe("heldReadingOf", () => {
  it("is the summary's reading only while the server holds it", () => {
    const served = summary({ mills: NOW, sgv: 66 });

    expect(heldReadingOf(served, 0)).toBeNull();
    expect(heldReadingOf(null, 0)).toBeNull();
    expect(heldReadingOf({ ...served, currentHoldsUntilMills: NOW + 1 }, 100)).toMatchObject({
      mills: NOW,
      sgv: 66,
      heldUntil: NOW - 99,
    });
  });
});
