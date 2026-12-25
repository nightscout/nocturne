import { describe, expect, it } from "vitest";
import { TrendBucketSize, TrendPeriod } from "#lib/api/index.js";
import { resolveTrendChoice } from "./trend-choice";

const { SixWeeks, ThreeMonths, SixMonths, TwelveMonths } = TrendPeriod;
const { Day, Week, Month } = TrendBucketSize;

describe("resolveTrendChoice", () => {
  it("opens on three months by week", () => {
    expect(resolveTrendChoice()).toEqual({ period: ThreeMonths, bucketSize: Week });
  });

  it.each([
    [SixWeeks, Day],
    [ThreeMonths, Day],
    [SixMonths, Week],
    [TwelveMonths, Week],
  ])("gives %s by day as %s bars", (period, bucketSize) => {
    expect(resolveTrendChoice(period, Day)).toEqual({ period, bucketSize });
  });

  it.each([SixWeeks, ThreeMonths, SixMonths, TwelveMonths])(
    "keeps weeks and months for %s",
    (p) => {
      expect(resolveTrendChoice(p, Week)).toEqual({ period: p, bucketSize: Week });
      expect(resolveTrendChoice(p, Month)).toEqual({ period: p, bucketSize: Month });
    }
  );

  it("keeps the part of an address it knows", () => {
    expect(resolveTrendChoice("TwoYears", "Month")).toEqual({
      period: ThreeMonths,
      bucketSize: Month,
    });
    expect(resolveTrendChoice("SixWeeks", "Hour")).toEqual({ period: SixWeeks, bucketSize: Week });
  });
});
