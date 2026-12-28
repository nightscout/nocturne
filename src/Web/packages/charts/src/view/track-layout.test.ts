import { describe, it, expect } from "vitest";
import {
  AXIS_HEADROOM,
  COB_AXIS_CARB_RATIO,
  computeNightscoutTrackLayout,
  computeTrackLayout,
  paddedAxisMax,
} from "./track-layout";

const noSwimLanes = { pumpMode: false, override: false, profile: false, activity: false };

function iobTrack(minIOB = 0) {
  const layout = computeTrackLayout(300, 400, 1, 2, { iob: true }, noSwimLanes, minIOB);
  return { layout, iobCob: layout.iobCob! };
}

describe("computeTrackLayout IOB track", () => {
  it("puts zero at the bottom when no IOB is negative", () => {
    const { layout, iobCob } = iobTrack();

    expect(iobCob.zero).toBe(layout.pixelToGlucoseDomain(iobCob.bottom));
    expect(iobCob.axisScale.domain()).toEqual([0, paddedAxisMax(0, 2)]);
  });

  it("raises zero above the bottom and spans the axis from the lowest IOB when IOB goes negative", () => {
    const { layout, iobCob } = iobTrack(-2);

    expect(iobCob.zero).toBeGreaterThan(layout.pixelToGlucoseDomain(iobCob.bottom));
    const share = 2 / (paddedAxisMax(-2, 2)! + 2);
    expect(iobCob.zero).toBeCloseTo(
      layout.pixelToGlucoseDomain(iobCob.bottom - share * iobCob.height)
    );
    expect(iobCob.axisScale.domain()).toEqual([-2, paddedAxisMax(-2, 2)]);
  });
});

describe("computeTrackLayout basal track", () => {
  it("cuts a rate above the axis at the edge of the lane", () => {
    const layout = computeTrackLayout(300, 400, 1, 2, { basal: true }, noSwimLanes, 0);
    const basal = layout.basal!;

    expect(basal.scale(1080)).toBeCloseTo(layout.pixelToGlucoseDomain(basal.bottom));
    expect(basal.scale(0.55)).toBeCloseTo(layout.pixelToGlucoseDomain(basal.bottom / 2));
  });
});

describe("computeTrackLayout with a limit the server has not sent", () => {
  const visible = { basal: true, iob: true, cob: true };

  it("draws no basal track without a basal limit", () => {
    expect(computeTrackLayout(300, 400, undefined, 2, visible, noSwimLanes, 0).basal).toBeNull();
  });

  it.each([
    [undefined, 0],
    [2, undefined],
  ])("draws no IOB track without both IOB limits (max %s, min %s)", (maxIOB, minIOB) => {
    expect(computeTrackLayout(300, 400, 1, maxIOB, visible, noSwimLanes, minIOB).iobCob).toBeNull();
  });

  it.each([
    ["basal", { basal: true }, [undefined, 2, 0]],
    ["IOB", { iob: true }, [1, undefined, undefined]],
    ["COB", { cob: true }, [1, 2, undefined]],
    ["all", { basal: true, iob: true, cob: true }, [undefined, undefined, undefined]],
  ] as const)(
    "keeps the space the legend gives the %s track, so the glucose track does not move when the limit arrives",
    (_name, visibility, unknown) => {
      const known = computeTrackLayout(300, 400, 1.7, 2, visibility, noSwimLanes, -1);
      const before = computeTrackLayout(
        300,
        400,
        unknown[0],
        unknown[1],
        visibility,
        noSwimLanes,
        unknown[2]
      );

      expect(before.ratios).toEqual(known.ratios);
      expect(before.glucose.top).toBe(known.glucose.top);
      expect(before.glucose.bottom).toBe(known.glucose.bottom);
      expect(before.glucose.height).toBe(known.glucose.height);
      expect(before.glucose.height).toBeLessThan(300);
    }
  );

  it("gives a track with an unknown limit no axis, scale or marks to draw", () => {
    const layout = computeTrackLayout(
      300,
      400,
      undefined,
      undefined,
      visible,
      noSwimLanes,
      undefined
    );

    expect(layout.basal).toBeNull();
    expect(layout.iobCob).toBeNull();
  });

  it("draws only the tracks the legend shows, whatever limits it has", () => {
    const shown = (visibility: { basal?: boolean; iob?: boolean; cob?: boolean }) => {
      const layout = computeTrackLayout(300, 400, 1, 2, visibility, noSwimLanes, 0);
      return [layout.basal !== null, layout.iobCob !== null];
    };

    expect(shown({ basal: true })).toEqual([true, false]);
    expect(shown({ iob: true })).toEqual([false, true]);
    expect(shown({ cob: true })).toEqual([false, true]);
    expect(shown({})).toEqual([false, false]);
  });

  it("draws the tracks on the limits it is given", () => {
    const layout = computeTrackLayout(300, 400, 1.7, 2, visible, noSwimLanes, -1);

    expect(layout.basal!.axisScale.domain()).toEqual([0, paddedAxisMax(0, 1.7)]);
    expect(layout.iobCob!.axisScale.domain()).toEqual([-1, paddedAxisMax(-1, 2)]);
  });
});

describe("paddedAxisMax", () => {
  it("adds headroom in proportion to the sent range", () => {
    expect(paddedAxisMax(0, 2)).toBeCloseTo(2 + 2 * AXIS_HEADROOM);
    expect(paddedAxisMax(-2, 2)).toBeCloseTo(2 + 4 * AXIS_HEADROOM);
  });

  it("holds at least the sent maximum, whatever the range", () => {
    expect(paddedAxisMax(0, 0.05)!).toBeGreaterThan(0.05);
    expect(paddedAxisMax(0, 400)!).toBeGreaterThan(400);
  });

  it.each([
    [0, 0],
    [1, 1],
    [2, 1],
    [0, Number.NaN],
  ])("is null for an empty range (%s to %s)", (min, max) => {
    expect(paddedAxisMax(min, max)).toBeNull();
  });
});

describe("computeTrackLayout with a range the server sent empty", () => {
  const visible = { basal: true, iob: true, cob: true };

  it("draws no lane for the zeros a reader without treatments.read is sent", () => {
    const layout = computeTrackLayout(300, 400, 0, 0, visible, noSwimLanes, 0);

    expect(layout.basal).toBeNull();
    expect(layout.iobCob).toBeNull();
    expect(layout.ratios.basal).toBe(0);
    expect(layout.ratios.iob).toBe(0);
    expect(layout.glucose.height).toBe(300);
  });

  it("draws no IOB lane when the lowest IOB is not below the highest", () => {
    expect(computeTrackLayout(300, 400, 1, 0.5, visible, noSwimLanes, 0.5).iobCob).toBeNull();
  });

  it("keeps the lane for its markers when the range is empty, with no series range", () => {
    const layout = computeTrackLayout(300, 400, 1, 0, visible, noSwimLanes, 0, true);

    expect(layout.iobCob).not.toBeNull();
    expect(layout.iobCobRanged).toBe(false);
    expect(layout.ratios.iob).toBe(0.18);
    const { iobCob } = layout;
    expect(
      [iobCob!.top, iobCob!.bottom, iobCob!.height, iobCob!.zero, iobCob!.scale(1)].every(
        Number.isFinite
      )
    ).toBe(true);
  });

  it("draws no lane for an empty range and no markers", () => {
    const layout = computeTrackLayout(300, 400, 1, 0, visible, noSwimLanes, 0, false);

    expect(layout.iobCob).toBeNull();
    expect(layout.ratios.iob).toBe(0);
  });

  it("scales the series when the range is not empty, markers or not", () => {
    expect(computeTrackLayout(300, 400, 1, 2, visible, noSwimLanes, 0, true).iobCobRanged).toBe(
      true
    );
  });

  it("draws no lane with markers when the legend shows neither IOB nor COB", () => {
    expect(
      computeTrackLayout(300, 400, 1, 0, { basal: true }, noSwimLanes, 0, true).iobCob
    ).toBeNull();
  });

  it("has no NaN in the glucose track beside an empty lane", () => {
    const { glucose } = computeTrackLayout(300, 400, 0, 0, visible, noSwimLanes, 0);

    expect(
      [glucose.top, glucose.bottom, glucose.height, glucose.zero, glucose.scale(120)].every(
        Number.isFinite
      )
    ).toBe(true);
  });
});

describe("computeTrackLayout with COB", () => {
  const visible = { basal: true, iob: true, cob: true };
  const lane = (maxIob: number, maxCob: number, carbRatio?: number) =>
    computeTrackLayout(300, 400, 1, maxIob, visible, noSwimLanes, 0, false, maxCob, carbRatio);

  it("puts COB above the IOB maximum inside the lane", () => {
    const { iobCob, iobRanged, cobRanged } = lane(1.2, 60);

    expect(iobCob).not.toBeNull();
    expect(iobRanged).toBe(true);
    expect(cobRanged).toBe(true);
    expect(iobCob!.scale(60 / COB_AXIS_CARB_RATIO)).toBeGreaterThanOrEqual(iobCob!.scale(1.2));
    expect(iobCob!.axisScale(60 / COB_AXIS_CARB_RATIO)).toBeGreaterThanOrEqual(iobCob!.top);
  });

  it("divides COB by the ratio it is given", () => {
    const { iobCob } = lane(1, 60, 5);

    expect(iobCob!.axisScale.domain()[1]).toBeCloseTo(12 * 1.1);
  });

  it("ranges the lane for COB when the IOB range is empty", () => {
    const layout = lane(0, 30);

    expect(layout.iobCob).not.toBeNull();
    expect(layout.iobCobRanged).toBe(true);
    expect(layout.iobRanged).toBe(false);
    expect(layout.cobRanged).toBe(true);
  });

  it("ranges only the IOB when the COB range is empty", () => {
    const layout = lane(2, 0);

    expect(layout.iobRanged).toBe(true);
    expect(layout.cobRanged).toBe(false);
  });

  it("draws no lane when both ranges are empty", () => {
    expect(lane(0, 0).iobCob).toBeNull();
  });
});

describe("computeNightscoutTrackLayout", () => {
  const layout = computeNightscoutTrackLayout(400, 400, 2);

  it("gives glucose the whole plot on a log scale from 30 to 510 mg/dL", () => {
    const { glucose } = layout;

    expect(glucose.top).toBe(0);
    expect(glucose.bottom).toBe(400);
    expect(glucose.axisScale(30)).toBeCloseTo(400);
    expect(glucose.axisScale(510)).toBeCloseTo(0);
    // Equal ratios take equal heights on a log scale.
    expect(glucose.axisScale(60) - glucose.axisScale(120)).toBeCloseTo(
      glucose.axisScale(120) - glucose.axisScale(240)
    );
  });

  it("keeps values under the domain on its bottom edge", () => {
    expect(layout.glucose.scale(10)).toBeCloseTo(layout.glucose.scale(30));
  });

  it("hangs basal from the top over a quarter of the plot, up to 1.1 times the highest rate", () => {
    const basal = layout.basal!;

    expect(basal.top).toBe(0);
    expect(basal.bottom).toBe(100);
    expect(basal.zero).toBe(layout.pixelToGlucoseDomain(0));
    expect(basal.scale(2.2)).toBeCloseTo(layout.pixelToGlucoseDomain(100));
  });

  it("cuts a rate above the axis at the edge of the lane", () => {
    expect(layout.basal!.scale(1080)).toBeCloseTo(layout.pixelToGlucoseDomain(100));
  });

  it("has no IOB/COB track or swim lanes", () => {
    expect(layout.iobCob).toBeNull();
    expect(Object.values(layout.swimLanes).some((lane) => lane.visible)).toBe(false);
  });

  it("draws no basal without a basal limit", () => {
    expect(computeNightscoutTrackLayout(400, 400, undefined).basal).toBeNull();
  });

  it("draws no basal for an empty range", () => {
    expect(computeNightscoutTrackLayout(400, 400, 0).basal).toBeNull();
  });
});
