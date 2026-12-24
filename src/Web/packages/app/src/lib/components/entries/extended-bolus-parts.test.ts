import { describe, expect, it } from "vitest";
import { BolusType } from "#lib/api/index.js";
import { missingBolusParts } from "./extended-bolus-parts.svelte";

const DUAL = { bolusType: BolusType.Dual, insulin: 5, immediateInsulin: 2, duration: 120 };
const SQUARE = { bolusType: BolusType.Square, insulin: 5, duration: 120 };
const SPLIT = expect.stringContaining("given at once");
const DURATION = expect.stringContaining("duration");

describe("what a new extended bolus needs", () => {
  it.each([
    ["a complete dual bolus", DUAL, []],
    ["nothing given at once", { ...DUAL, immediateInsulin: 0 }, []],
    ["all given at once", { ...DUAL, immediateInsulin: 5 }, []],
    ["no split", { ...DUAL, immediateInsulin: null }, [SPLIT]],
    ["less than 0 at once", { ...DUAL, immediateInsulin: -0.1 }, [SPLIT]],
    ["more at once than there is", { ...DUAL, immediateInsulin: 5.1 }, [SPLIT]],
    ["no duration", { ...DUAL, duration: undefined }, [DURATION]],
    ["a duration of 0", { ...DUAL, duration: 0 }, [DURATION]],
    ["the longest duration", { ...DUAL, duration: 720 }, []],
    ["a longer duration", { ...DUAL, duration: 721 }, [DURATION]],
    ["neither", { bolusType: BolusType.Dual, insulin: 5 }, [SPLIT, DURATION]],
    ["a complete square bolus", SQUARE, []],
    ["a square bolus with no duration", { ...SQUARE, duration: null }, [DURATION]],
    ["a normal bolus", { bolusType: BolusType.Normal, insulin: 5 }, []],
    ["a bolus of no type", { insulin: 5 }, []],
  ])("%s", (_, bolus, reasons) => {
    expect(missingBolusParts(bolus)).toEqual(reasons);
  });

  it("tells a person who does not know the split what to select", () => {
    expect(missingBolusParts({ ...DUAL, immediateInsulin: null })[0]).toContain('"Normal"');
  });
});

describe("what a stored extended bolus needs", () => {
  const bare = { bolusType: BolusType.Dual, insulin: 5 };

  it.each([
    ["stays as its source sent it", bare, bare, []],
    ["takes the split", { ...bare, immediateInsulin: 2 }, bare, []],
    ["takes no split over its insulin", { ...bare, immediateInsulin: 6 }, bare, [SPLIT]],
    ["keeps its split", { ...DUAL, immediateInsulin: null }, DUAL, [SPLIT]],
    ["keeps its duration", { ...DUAL, duration: null }, DUAL, [DURATION]],
    ["keeps a duration too long", { ...DUAL, duration: 900 }, { ...DUAL, duration: 900 }, []],
    ["takes none too long", { ...DUAL, duration: 901 }, { ...DUAL, duration: 900 }, [DURATION]],
  ])("it %s", (_, bolus, stored, reasons) => {
    expect(missingBolusParts(bolus, stored)).toEqual(reasons);
  });
});
