import { describe, expect, it } from "vitest";
import { BodySite } from "#lib/api/index.js";
import { FIGURE, ZONE_SHAPES, boundsOf, centerOf, type BodyView, type TouchArea } from "./body-map";

/**
 * The 26 zones of AAPS and the view its drawings have each one on, with its height there: from the
 * crown (0) to the soles (1), at the middle of the zone in the drawing of the man.
 */
const AAPS_ZONES: Record<Exclude<BodySite, BodySite.Other>, [view: BodyView, height: number]> = {
  [BodySite.FrontRightUpperChest]: ["front", 0.194],
  [BodySite.FrontLeftUpperChest]: ["front", 0.194],
  [BodySite.SideRightUpperArm]: ["front", 0.269],
  [BodySite.SideLeftUpperArm]: ["front", 0.269],
  [BodySite.BackRightUpperArm]: ["back", 0.279],
  [BodySite.BackLeftUpperArm]: ["back", 0.279],
  [BodySite.SideRightUpperAbdomen]: ["front", 0.401],
  [BodySite.SideLeftUpperAbdomen]: ["front", 0.401],
  [BodySite.SideRightLowerAbdomen]: ["front", 0.453],
  [BodySite.SideLeftLowerAbdomen]: ["front", 0.453],
  [BodySite.FrontRightUpperAbdomen]: ["front", 0.401],
  [BodySite.FrontLeftUpperAbdomen]: ["front", 0.401],
  [BodySite.FrontRightLowerAbdomen]: ["front", 0.456],
  [BodySite.FrontLeftLowerAbdomen]: ["front", 0.456],
  [BodySite.BackRightButtock]: ["back", 0.501],
  [BodySite.BackLeftButtock]: ["back", 0.501],
  [BodySite.BackRightLowerBack]: ["back", 0.417],
  [BodySite.BackLeftLowerBack]: ["back", 0.417],
  [BodySite.FrontRightUpperThigh]: ["front", 0.591],
  [BodySite.FrontLeftUpperThigh]: ["front", 0.591],
  [BodySite.FrontRightLowerThigh]: ["front", 0.644],
  [BodySite.FrontLeftLowerThigh]: ["front", 0.644],
  [BodySite.SideRightUpperThigh]: ["back", 0.617],
  [BodySite.SideLeftUpperThigh]: ["back", 0.617],
  [BodySite.SideRightLowerThigh]: ["back", 0.669],
  [BodySite.SideLeftLowerThigh]: ["back", 0.669],
};

/** The crown and the soles of the figure, whose legs go on below the picture. */
const CROWN = 8;
const SOLES = 472;

/** Pixels for each unit of the figure where it is smallest: two views and a gap of 8 in 448 pixels. */
const SMALLEST_SCALE = (448 - 8) / 2 / FIGURE.width;

const shapeOf = (zone: BodySite) => ZONE_SHAPES.find((shape) => shape.zone === zone)!;
const right = ({ x, width }: TouchArea) => x + width;
const bottom = ({ y, height }: TouchArea) => y + height;
const overlap = (a: TouchArea, b: TouchArea) =>
  a.x < right(b) && b.x < right(a) && a.y < bottom(b) && b.y < bottom(a);

describe("the shapes of the body map", () => {
  it("draws exactly the zones of AAPS, each on the view and at the height that AAPS has it", () => {
    expect(Object.values(BodySite).toSorted()).toEqual(
      [...Object.keys(AAPS_ZONES), BodySite.Other].toSorted()
    );
    expect(Object.fromEntries(ZONE_SHAPES.map(({ zone, view }) => [zone, view]))).toEqual(
      Object.fromEntries(Object.entries(AAPS_ZONES).map(([zone, [view]]) => [zone, view]))
    );
    expect(ZONE_SHAPES).toHaveLength(26);
    for (const shape of ZONE_SHAPES) {
      const height = (centerOf(shape)[1] - CROWN) / (SOLES - CROWN);
      const [, expected] = AAPS_ZONES[shape.zone as keyof typeof AAPS_ZONES];
      expect(Math.abs(height - expected), shape.zone).toBeLessThan(0.02);
    }
  });

  it("puts the right of the body on the left of the front and on the right of the back", () => {
    for (const shape of ZONE_SHAPES) {
      const isLeftOfPicture = centerOf(shape)[0] < FIGURE.width / 2;
      const isRightOfBody = shape.zone.includes(" Right ");
      expect(isLeftOfPicture, shape.zone).toBe(isRightOfBody === (shape.view === "front"));
    }
  });

  it("puts the zones of the side outside the ones of the front, with the navel between them free", () => {
    const upper = boundsOf(shapeOf(BodySite.FrontRightUpperAbdomen));
    const lower = boundsOf(shapeOf(BodySite.FrontRightLowerAbdomen));
    expect(right(boundsOf(shapeOf(BodySite.SideRightUpperAbdomen)))).toBeLessThanOrEqual(upper.x);
    expect(right(boundsOf(shapeOf(BodySite.SideRightLowerAbdomen)))).toBeLessThanOrEqual(lower.x);
    expect([right(upper), boundsOf(shapeOf(BodySite.FrontLeftUpperAbdomen)).x]).toEqual([
      FIGURE.width / 2,
      FIGURE.width / 2,
    ]);
    expect(right(boundsOf(shapeOf(BodySite.BackLeftLowerBack)))).toBeLessThan(FIGURE.width / 2);
  });

  it("gives each zone an area for a finger that holds its shape and meets no other one", () => {
    for (const shape of ZONE_SHAPES) {
      const { touch } = shape;
      const drawn = boundsOf(shape);
      expect(touch.x <= drawn.x && right(touch) >= right(drawn), shape.zone).toBe(true);
      expect(touch.y <= drawn.y && bottom(touch) >= bottom(drawn), shape.zone).toBe(true);
      expect(Math.min(touch.width, touch.height) * SMALLEST_SCALE, shape.zone).toBeGreaterThan(24);
      expect(touch.x >= 0 && right(touch) <= FIGURE.width, shape.zone).toBe(true);
      const met = ZONE_SHAPES.filter(
        (other) => other !== shape && other.view === shape.view && overlap(touch, other.touch)
      );
      expect(
        met.map((other) => other.zone),
        shape.zone
      ).toEqual([]);
    }
  });
});
