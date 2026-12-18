/**
 * A comparison's figures in the viewer's own terms, where the report view's numbers and units would
 * not be: a carb ratio in the format the viewer chose, and minutes as a duration. Every other
 * figure keeps the view's words.
 */
import type { ComparisonFigureText } from "@nocturne/charts/core";
import type { CarbRatioFormat } from "#lib/stores/appearance-store.svelte.js";
import {
  formatInsulinToCarbRatio,
  unitsPerTenGrams,
  writesUnitsPerTenGrams,
} from "#lib/utils/formatting.js";
import { formatMinutesDuration } from "#lib/utils/duration.svelte.js";

/** The comparison figure the API writes as grams per unit. */
const CARB_RATIO = "icr";

function signed(value: number, text: (magnitude: number) => string): string {
  return value === 0 ? `±${text(0)}` : `${value > 0 ? "+" : "−"}${text(Math.abs(value))}`;
}

/** The words for a comparison's figures with the viewer's carb ratio format. */
export function comparisonFigureText(format: CarbRatioFormat): ComparisonFigureText {
  return ({ metric, unit, a, b, delta }) => {
    if (unit === "min")
      return {
        a: a === null ? undefined : formatMinutesDuration(a),
        b: b === null ? undefined : formatMinutesDuration(b),
        delta: delta === null ? undefined : signed(delta, formatMinutesDuration),
      };
    if (metric !== CARB_RATIO) return undefined;
    // In units per 10 g the change is the change in that figure, which runs the other way to the grams per unit.
    const perTen = writesUnitsPerTenGrams(format) && a !== null && b !== null && a > 0 && b > 0;
    return {
      a: a === null ? undefined : formatInsulinToCarbRatio(a, format),
      b: b === null ? undefined : formatInsulinToCarbRatio(b, format),
      delta: perTen
        ? signed(unitsPerTenGrams(b) - unitsPerTenGrams(a), (n) => `${n.toFixed(2)} U/10 g`)
        : undefined,
    };
  };
}
