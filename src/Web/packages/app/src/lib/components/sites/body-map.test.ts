import { describe, expect, it } from "vitest";
import { BodySite } from "#lib/api/index.js";
import { FIGURE, ZONE_SHAPES, centerOf } from "./body-map";

describe("the shapes of the body map", () => {
  it("draws each zone once, and Other nowhere", () => {
    const zones = Object.values(BodySite).filter((zone) => zone !== BodySite.Other);
    expect(ZONE_SHAPES.map((shape) => shape.zone).toSorted()).toEqual(zones.toSorted());
  });

  it("draws a zone on the view that its name gives, and one on the side on the front", () => {
    for (const { zone, view } of ZONE_SHAPES) {
      expect(view, zone).toBe(zone.startsWith("Back") ? "back" : "front");
    }
  });

  it("puts the right of the body on the left of the front and on the right of the back", () => {
    for (const shape of ZONE_SHAPES) {
      const isLeftOfPicture = centerOf(shape)[0] < FIGURE.width / 2;
      const isRightOfBody = shape.zone.includes(" Right ");
      expect(isLeftOfPicture, shape.zone).toBe(isRightOfBody === (shape.view === "front"));
    }
  });

  it("keeps the zones apart and inside the picture", () => {
    for (const shape of ZONE_SHAPES) {
      const [x, y] = centerOf(shape);
      expect(x > 0 && x < FIGURE.width && y > 0 && y < FIGURE.height, shape.zone).toBe(true);
      const near = ZONE_SHAPES.filter((other) => {
        const [ox, oy] = centerOf(other);
        return other !== shape && other.view === shape.view && Math.hypot(ox - x, oy - y) < 14;
      });
      expect(
        near.map((other) => other.zone),
        shape.zone
      ).toEqual([]);
    }
  });
});
