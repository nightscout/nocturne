/** The most places Intl writes after the decimal mark. */
const MOST_PLACES = 20;

export interface PercentOptions {
  /**
   * Places after the decimal mark. A number is shown always: 0 for a whole figure, 1 for one place.
   * `{ upTo }` rounds to at most that many and drops trailing zeros. "typed" keeps the places the
   * figure has.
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

function formatter(locale: string, options: PercentOptions): Intl.NumberFormat {
  const { min, max } = places(options.digits);
  return new Intl.NumberFormat(locale, {
    style: "unit",
    unit: "percent",
    minimumFractionDigits: min,
    maximumFractionDigits: max,
    signDisplay: options.signed ? "exceptZero" : "auto",
  });
}

/**
 * A figure that is already a percentage (7.1, not 0.071) as text in the locale, with the percent
 * sign where that locale puts it: "7.1%" in English, "7,1 %" in German.
 */
export function formatPercent(value: number, locale: string, options: PercentOptions): string {
  return formatter(locale, options).format(value);
}

/** A percentage with its number and its sign apart, for a design that sets the sign smaller. */
export interface PercentFigure {
  text: string;
  sign: string;
}

/**
 * {@link formatPercent} in two texts: the number and the sign. They carry no order; a caller draws
 * the sign after the number.
 */
export function formatPercentFigure(
  value: number,
  locale: string,
  options: PercentOptions
): PercentFigure {
  const parts = formatter(locale, options).formatToParts(value);
  const join = (sign: boolean) =>
    parts
      .filter((part) => (part.type === "unit") === sign)
      .map((part) => part.value)
      .join("")
      .trim();
  return { text: join(false), sign: join(true) };
}

/**
 * Two percentages as a range in the locale: "10% – 20%" in English and "10–20 %" in German. One
 * text when both ends read the same.
 */
export function formatPercentRange(
  low: number,
  high: number,
  locale: string,
  options: PercentOptions
): string {
  const format = formatter(locale, options);
  const lowText = format.format(low);
  return lowText === format.format(high) ? lowText : format.formatRange(low, high);
}
