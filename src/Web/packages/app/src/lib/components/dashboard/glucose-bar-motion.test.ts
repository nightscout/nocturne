import { expect, it } from "vitest";
import { inCorner, type FieldShape } from "./glucose-bar-motion.js";

it("keeps a control in its corner, and never below the field that is lower than the two", () => {
  const shape: FieldShape = {
    width: 1151,
    height: 330,
    barHeight: 72,
    grow: 0,
    full: { leading: { x: 9, y: 9, width: 66, height: 66 } },
    bar: {},
  };
  const lowerEdge = (hidden: number) => 9 + 66 + inCorner(shape, hidden).y;

  expect(inCorner(shape, 100).y).toBe(100);
  expect(lowerEdge(255)).toBe(330);
  expect(lowerEdge(257)).toBe(330);
});
