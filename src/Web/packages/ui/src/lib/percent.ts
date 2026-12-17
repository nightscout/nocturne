/** The most places Intl writes after the decimal mark. */
const MOST_PLACES = 20;

export interface PercentOptions {
  /**
   * Places after the decimal mark. A number is shown always: 0 for a whole figure, 1 for one place.
   * `{ upTo }` rounds to at most that many and drops trailing zeros. "typed" keeps the places the
   * figure has, for one a person entered.
   */
  digits: number | { upTo: number } | "typed";
  /** Show a "+" before a figure above zero, and no sign on zero. */
  signed?: boolean;
}

function places(digits: PercentOptions["digits"]): { min: number; max: number } {
  if (digits === "typed") return { min: 0, max: MOST_PLACES };
  if (typeof digits === "number") return { min: digits, max: digits };
  return { min: 0, max: digits.upTo };
}

/**
 * A figure that is already a percentage (7.1, not 0.071) as text in the locale, with the percent
 * sign where that locale puts it: "7.1%" in English, "7,1 %" in German.
 */
export function formatPercent(value: number, locale: string, options: PercentOptions): string {
  const { min, max } = places(options.digits);
  return value.toLocaleString(locale, {
    style: "unit",
    unit: "percent",
    minimumFractionDigits: min,
    maximumFractionDigits: max,
    signDisplay: options.signed ? "exceptZero" : "auto",
  });
}
