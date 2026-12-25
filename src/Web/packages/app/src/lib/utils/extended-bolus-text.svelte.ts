/**
 * Said beside an insulin on board that holds an extended bolus whose parts or duration the server
 * does not know.
 */
export function extendedBolusCountedWholeText(): string {
  return "Counted as given all at once, because its details are not known. The IOB can be too high or too low.";
}
