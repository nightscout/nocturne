import { describe, it, expect } from "vitest";
import { computeNightscoutTrackLayout, computeTrackLayout } from "./track-layout";

const noSwimLanes = { pumpMode: false, override: false, profile: false, activity: false };

function iobTrack(minIOB = 0) {
  const layout = computeTrackLayout(300, 400, 1, 2, { iob: true }, noSwimLanes, minIOB);
  return { layout, iobCob: layout.iobCob! };
}

describe("computeTrackLayout IOB track", () => {
  it("puts zero at the bottom when no IOB is negative", () => {
    const { layout, iobCob } = iobTrack();

    expect(iobCob.zero).toBe(layout.pixelToGlucoseDomain(iobCob.bottom));
    expect(iobCob.axisScale.domain()).toEqual([0, 2]);
  });

  it("raises zero above the bottom and spans the axis from the lowest IOB when IOB goes negative", () => {
    const { layout, iobCob } = iobTrack(-2);

    expect(iobCob.zero).toBeGreaterThan(layout.pixelToGlucoseDomain(iobCob.bottom));
    expect(iobCob.zero).toBeCloseTo(layout.pixelToGlucoseDomain((iobCob.top + iobCob.bottom) / 2));
    expect(iobCob.axisScale.domain()).toEqual([-2, 2]);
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
      const before = computeTrackLayout(300, 400, unknown[0], unknown[1], visibility, noSwimLanes, unknown[2]);

      expect(before.ratios).toEqual(known.ratios);
      expect(before.glucose.top).toBe(known.glucose.top);
      expect(before.glucose.bottom).toBe(known.glucose.bottom);
      expect(before.glucose.height).toBe(known.glucose.height);
      expect(before.glucose.height).toBeLessThan(300);
    }
  );

  it("gives a track with an unknown limit no axis, scale or marks to draw", () => {
    const layout = computeTrackLayout(300, 400, undefined, undefined, visible, noSwimLanes, undefined);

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

    expect(layout.basal!.axisScale.domain()).toEqual([0, 1.7]);
    expect(layout.iobCob!.axisScale.domain()).toEqual([-1, 2]);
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

  it("has no IOB/COB track or swim lanes", () => {
    expect(layout.iobCob).toBeNull();
    expect(Object.values(layout.swimLanes).some((lane) => lane.visible)).toBe(false);
  });

  it("draws no basal without a basal limit", () => {
    expect(computeNightscoutTrackLayout(400, 400, undefined).basal).toBeNull();
  });
});
