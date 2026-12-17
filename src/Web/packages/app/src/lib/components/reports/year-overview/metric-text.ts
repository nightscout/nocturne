import { bgText, getUnitLabel, typedPercent, type GlucoseUnits } from "#lib/utils/formatting.js";

/**
 * A metric value as text without its unit. A percentage carries its sign, so its unit label is
 * empty.
 */
export function metricValueText(
  value: number,
  glucose: boolean,
  units: GlucoseUnits,
  unit: string
): string {
  if (glucose) return bgText(value, units);
  const rounded = Math.round(value * 1000) / 1000;
  return unit === "%" ? typedPercent(rounded) : String(rounded);
}

/** The unit written after {@link metricValueText}. */
export function metricUnitLabel(glucose: boolean, units: GlucoseUnits, unit: string): string {
  if (glucose) return getUnitLabel(units);
  return unit === "%" ? "" : unit;
}
