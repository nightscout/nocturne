import { a1cName, a1cUnits } from "#lib/stores/appearance-store.svelte.js";
import type { A1cDisplayValue } from "@nocturne/api-client";
import {
  fixedPercent,
  fixedPercentRange,
  onePlacePercent,
  percentFigure,
} from "#lib/utils/formatting.js";
import type { PercentFigure } from "@nocturne/ui/percent";

export function a1cLabel(estimated = false): string {
  return `${estimated ? "e" : ""}${a1cName.current}`;
}

export function a1cUnitLabel(): string {
  return a1cUnits.current === "percent" ? "%" : "mmol/mol";
}

export function a1cDisplayValue<T>(
  value: { percent?: T; mmolMol?: T } | null | undefined
): T | undefined {
  return a1cUnits.current === "percent" ? value?.percent : value?.mmolMol;
}

export function formatA1cValue(value: A1cDisplayValue | null | undefined): string {
  return formatA1cNumber(a1cDisplayValue(value));
}

/** One digit more than a lab report: two decimals for percent, one for mmol/mol. */
function a1cDecimals(): number {
  return a1cUnits.current === "percent" ? 2 : 1;
}

export function formatA1cNumber(value: number | null | undefined): string {
  if (value == null || !Number.isFinite(value)) return "–";
  return value.toFixed(a1cDecimals());
}

export function formatA1c(value: A1cDisplayValue | null | undefined): string {
  const number = a1cDisplayValue(value);
  if (number == null || !Number.isFinite(number)) return "–";
  return a1cUnits.current === "percent"
    ? fixedPercent(number, a1cDecimals())
    : `${formatA1cNumber(number)} ${a1cUnitLabel()}`;
}

/**
 * The A1c as a figure for a strip: a percentage's parts carry its sign, so {@link a1cFigureUnit} is
 * empty then.
 */
export function formatA1cFigure(value: A1cDisplayValue | null | undefined): string | PercentFigure {
  const number = a1cDisplayValue(value);
  if (a1cUnits.current !== "percent" || number == null || !Number.isFinite(number)) {
    return formatA1cValue(value);
  }
  return percentFigure(number, a1cDecimals());
}

export function a1cFigureUnit(): string | undefined {
  return a1cUnits.current === "percent" ? undefined : a1cUnitLabel();
}

/** An A1c zone's range, "5.70% – 6.40%", or "> 6.50%" for the last band, in the A1c unit. */
export function formatA1cZone(low: number, high: number, isLast: boolean): string {
  if (a1cUnits.current === "percent") {
    return isLast
      ? `> ${fixedPercent(low, a1cDecimals())}`
      : fixedPercentRange(low, high, a1cDecimals());
  }
  const unit = a1cUnitLabel();
  return isLast
    ? `> ${formatA1cNumber(low)} ${unit}`
    : `${formatA1cNumber(low)}–${formatA1cNumber(high)} ${unit}`;
}

/** A GMI is never below 3.31, so the API's 0 for no data is a missing value too. */
export function formatGmi(percent: number | null | undefined): string {
  if (percent == null || !Number.isFinite(percent) || percent <= 0) return "–";
  return onePlacePercent(percent);
}
