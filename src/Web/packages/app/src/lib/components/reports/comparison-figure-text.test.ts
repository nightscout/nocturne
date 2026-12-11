import { describe, expect, it } from "vitest";
import { comparisonFigureText } from "./comparison-figure-text.js";

const figure = (
  metric: string,
  unit: string,
  a: number | null,
  b: number | null,
  delta: number | null
) => ({ metric, unit, a, b, delta });

describe("a comparison's figures in the viewer's terms", () => {
  it("writes minutes as a duration, and a change in them as a signed one", () => {
    const text = comparisonFigureText("1:x");

    expect(text(figure("lowMinutesPerDay", "min", 0, 90, 90))).toEqual({
      a: "0m",
      b: "1h 30m",
      delta: "+1h 30m",
    });
    expect(text(figure("highMinutesPerDay", "min", 60, 60, 0))?.delta).toBe("±0m");
    expect(text(figure("highMinutesPerDay", "min", 75, 30, -45))?.delta).toBe("−45m");
    expect(text(figure("lowMinutesPerDay", "min", null, 30, null))).toEqual({
      a: undefined,
      b: "30m",
      delta: undefined,
    });
  });

  it("writes a carb ratio in the viewer's format, and its change in grams per unit unless that is units per 10 g", () => {
    expect(comparisonFigureText("1:x")(figure("icr", "g/U", 10, 11, 1))).toEqual({
      a: "1:10.0",
      b: "1:11.0",
      delta: undefined,
    });
    expect(comparisonFigureText("g/U")(figure("icr", "g/U", 10, 11, 1))).toEqual({
      a: "10.0 g/U",
      b: "11.0 g/U",
      delta: undefined,
    });
    expect(comparisonFigureText("U/10g")(figure("icr", "g/U", 7.04, 8, 0.96))).toEqual({
      a: "1.42 U/10 g",
      b: "1.25 U/10 g",
      delta: "−0.17 U/10 g",
    });
    expect(
      comparisonFigureText("U/10g")(figure("icr", "g/U", null, 8, null))?.delta
    ).toBeUndefined();
  });

  it("leaves every other figure to the view", () => {
    const text = comparisonFigureText("U/10g");

    for (const f of [
      figure("inRange", "%", 60, 65, 5),
      figure("mean", "mg/dL", 150, 140, -10),
      figure("carbsPerDay", "g", 150, 180, 30),
    ])
      expect(text(f)).toBeUndefined();
  });
});
