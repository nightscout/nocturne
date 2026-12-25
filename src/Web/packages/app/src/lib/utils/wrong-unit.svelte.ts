import type { TherapyGlucoseField, WrongUnitRule } from "#lib/api/index.js";
import { getUnitLabel, type GlucoseUnits } from "#lib/utils/formatting.js";

/** The note under a typed value that the server's checks read as a value in the other glucose unit. */
export function wrongUnitWarning(
  rules: readonly WrongUnitRule[],
  field: TherapyGlucoseField,
  units: GlucoseUnits
) {
  return (value: number): string | undefined => {
    const flagged = rules.some(
      (r) =>
        r.field === field &&
        r.glucoseUnits === units &&
        ((r.below != null && value < r.below) || (r.above != null && value > r.above))
    );
    if (!flagged) return undefined;

    const unitLabel = getUnitLabel(units);
    const otherUnitLabel = getUnitLabel(units === "mmol" ? "mg/dl" : "mmol");
    return `This looks like a value in ${otherUnitLabel}, but these fields are in ${unitLabel}. Check which unit the number from the care team is in.`;
  };
}
