import { describe, it, expect } from "vitest";
import { ChartAreaMode, ChartColorMode, PredictionDisplayMode } from "@nocturne/api-client";
import {
  areaModeDescription,
  areaModeLabel,
  colorModeLabel,
  predictionModeLabel,
  predictionModeToggle,
} from "./chart-option-labels.svelte";

describe("chart option labels", () => {
  it.each(Object.values(PredictionDisplayMode))("%s has a label", (mode) => {
    expect(predictionModeLabel(mode)).not.toBe(mode);
  });

  it.each(Object.values(ChartColorMode))("%s has a label", (mode) => {
    expect(colorModeLabel(mode)).not.toBe(mode);
  });

  it.each(Object.values(ChartAreaMode))("%s has a label and a description", (mode) => {
    expect(areaModeLabel(mode)).not.toBe(mode);
    expect(areaModeDescription(mode)).toMatch(/\.$/);
  });

  it("keeps the wording the chart settings show", () => {
    expect(Object.values(PredictionDisplayMode).map(predictionModeLabel)).toEqual([
      "Cone",
      "Lines",
      "Main",
      "IOB",
      "Zero temp",
      "UAM",
      "COB",
    ]);
    expect(Object.values(ChartColorMode).map(colorModeLabel)).toEqual([
      "Continuous gradient",
      "Threshold bands",
      "Single color",
    ]);
    expect(Object.values(ChartAreaMode).map(areaModeLabel)).toEqual([
      "Off",
      "Full",
      "Fade (Trio style)",
      "Outside target only",
    ]);
  });

  it("offers the toggle group the five modes it always did, in the order the server serves them", () => {
    const offered = Object.values(PredictionDisplayMode).filter((mode) =>
      predictionModeToggle(mode)
    );

    expect(offered).toEqual([
      PredictionDisplayMode.Cone,
      PredictionDisplayMode.Lines,
      PredictionDisplayMode.Iob,
      PredictionDisplayMode.Zt,
      PredictionDisplayMode.Uam,
    ]);
    expect(predictionModeToggle(PredictionDisplayMode.Zt)).toEqual({
      label: "ZT",
      title: "Zero temp",
    });
  });

  it("words every toggle and its hint", () => {
    expect(
      Object.values(PredictionDisplayMode).flatMap((mode) => {
        const toggle = predictionModeToggle(mode);
        return toggle ? [toggle] : [];
      })
    ).toEqual([
      { label: "Cone", title: "Cone of probabilities" },
      { label: "Lines", title: "All prediction lines" },
      { label: "IOB", title: "IOB only" },
      { label: "ZT", title: "Zero temp" },
      { label: "UAM", title: "UAM" },
    ]);
  });
});
