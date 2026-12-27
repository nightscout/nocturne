/**
 * Said beside an insulin on board that holds an extended bolus whose parts or duration the server
 * does not know.
 */
export function extendedBolusCountedWholeText(): string {
  return "Counted as given all at once, because its details are not known. The IOB can be too high or too low.";
}

/** Said of an extended bolus in the basal area that another source reported as a bolus. */
export function basalCountedByBolusText(units: string, time: string): string {
  return `The bolus of ${units}U at ${time} includes the insulin above the scheduled basal.`;
}

/** Said of a bolus whose extended part another source reported as a temp basal. */
export function extendedPartInBasalText(): string {
  return "The basal area also shows the extended part of this bolus. It is the same insulin.";
}
