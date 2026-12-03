// The growth slide's chart, shared with its share card so both draw the same state.
import { WrappedGrowthFigure, type WrappedGrowthPayload } from "@nocturne/api-client";
import type { Build } from "../engine/dot-field.svelte.js";
import type { Paint } from "../engine/paints.js";
import { waffle100, waffles } from "./formations.js";

/** The colour of a share of time; null for a figure that is not a share of time. */
export function growthFocus(figure: WrappedGrowthFigure | undefined): Paint | null {
  switch (figure) {
    case WrappedGrowthFigure.TimeInRange:
      return "range";
    case WrappedGrowthFigure.TimeAbove:
      return "high";
    case WrappedGrowthFigure.TimeVeryHigh:
      return "vhigh";
    case WrappedGrowthFigure.TimeBelow:
      return "low";
    default:
      return null;
  }
}

/** GMI is drawn a dot per 0.1%, CV a dot per percentage point. */
export const growthDotsPerPoint = (figure: WrappedGrowthFigure | undefined) => (figure === WrappedGrowthFigure.Gmi ? 10 : 1);

/**
 * A share of time as a waffle of 100, of the first 90 days until `later` and of the last 90 after;
 * any other figure as both periods side by side.
 */
export function growthWaffle(growth: WrappedGrowthPayload, later: boolean): Build {
  const from = growth.from ?? 0;
  const to = growth.to ?? 0;
  const focus = growthFocus(growth.figure);
  if (focus) return waffle100(later ? to : from, focus);
  const per = growthDotsPerPoint(growth.figure);
  return waffles(
    [
      { n: Math.round(from * per), c: "white", a: 0.45 },
      { n: Math.round(to * per), c: "accent" },
    ],
    10,
  );
}
