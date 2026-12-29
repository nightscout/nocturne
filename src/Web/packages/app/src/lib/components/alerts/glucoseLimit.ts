/** The glucose most sensors report as a number, in mg/dL. */
export const MIN_GLUCOSE_MGDL = 40;
export const MAX_GLUCOSE_MGDL = 400;

/** Whether a glucose limit is one that sensors report. False for `NaN`. */
export function isReportedGlucose(mgdl: number): boolean {
  return mgdl >= MIN_GLUCOSE_MGDL && mgdl <= MAX_GLUCOSE_MGDL;
}

/** Whether no glucose that sensors report meets the comparison, so it is possibly never true. */
export function isOutOfReach(operator: string | undefined, mgdl: number): boolean {
  switch (operator) {
    case "<":
    case "<=":
      return mgdl < MIN_GLUCOSE_MGDL;
    case ">":
    case ">=":
      return mgdl > MAX_GLUCOSE_MGDL;
    default:
      return !isReportedGlucose(mgdl);
  }
}
