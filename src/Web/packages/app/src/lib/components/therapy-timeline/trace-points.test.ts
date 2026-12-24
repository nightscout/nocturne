import { expect, it } from "vitest";
import { tracePoints } from "./trace-runs";

it("reads the average, the low and the high of a bucket each from its own field", () => {
  expect(tracePoints([{ mills: 300_000, average: 120, min: 100, max: 145 }])).toMatchObject([
    { t: 300_000, v: 120, low: 100, high: 145 },
  ]);
});
