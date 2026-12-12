import { describe, expect, it } from "vitest";
import { HYPNOGRAM_LANE_ORDER, SLEEP_COMPOSITION_SEGMENTS } from "./sleep-stages";
import { sleepLaneLabel } from "./sleep-stage-labels.svelte";

describe("sleepLaneLabel", () => {
  it("names every composition segment by its lane", () => {
    expect(SLEEP_COMPOSITION_SEGMENTS.map((segment) => sleepLaneLabel(segment.lane))).toEqual([
      "Deep",
      "REM",
      "Light",
      "Unspecified",
    ]);
  });

  it("names every hypnogram lane", () => {
    expect(HYPNOGRAM_LANE_ORDER.map(sleepLaneLabel)).toEqual(["Awake", "REM", "Light", "Deep"]);
  });
});
