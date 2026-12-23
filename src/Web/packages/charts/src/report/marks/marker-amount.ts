import type { ChartFormat } from "../../format.js";
import { formatDisplayGlucoseText } from "@nocturne/ui/glucose";
import { glucoseUnitsOf, type ReportLayer } from "../types.js";

/**
 * A BG check's amount as text: glucose in the unit of the marker layer's own field, to the places
 * of that unit. A layer that names no glucose unit keeps the amount's own decimals.
 */
export function bgCheckText(
  amount: number,
  layer: Pick<ReportLayer, "fields" | "unit">,
  format: ChartFormat
): string {
  const own = layer.fields.find((field) => field.marker === "bg_check");
  const units = glucoseUnitsOf(own ?? { unit: layer.unit });
  return units
    ? formatDisplayGlucoseText(amount, units, format.locale)
    : new Intl.NumberFormat(format.locale, { maximumFractionDigits: 1 }).format(amount);
}
