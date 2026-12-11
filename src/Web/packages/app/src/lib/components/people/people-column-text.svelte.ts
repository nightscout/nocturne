// A .svelte.ts module so wuchale extracts its strings; it holds no runes.
import { PeopleColumn, type TenantReviewThresholds } from "@nocturne/api-client";
import { aboveLabel, belowLabel } from "./review-phrases.svelte.js";

/**
 * A column as the Columns menu names it. A glucose band is named by its edge where `thresholds`,
 * the review's own, give it.
 */
export function columnName(column: PeopleColumn, thresholds?: TenantReviewThresholds): string {
  switch (column) {
    case PeopleColumn.Glucose:
      return "Glucose";
    case PeopleColumn.ReadingAge:
      return "Reading age";
    case PeopleColumn.RecentGlucose:
      return "Last 3 hours";
    case PeopleColumn.Alerts:
      return "Alerts";
    case PeopleColumn.Iob:
      return "IOB, insulin on board";
    case PeopleColumn.Cob:
      return "COB, carbs on board";
    case PeopleColumn.Reservoir:
      return "Reservoir";
    case PeopleColumn.PumpBattery:
      return "Pump battery";
    case PeopleColumn.Trackers:
      return "Trackers";
    case PeopleColumn.TimeInRanges:
      return "Time in ranges";
    case PeopleColumn.TimeBelow:
      return thresholds?.low != null ? belowLabel(thresholds.low) : "Below range";
    case PeopleColumn.TimeAbove:
      return thresholds?.high != null ? aboveLabel(thresholds.high) : "Above range";
    case PeopleColumn.TimeInRangeChange:
      return "TIR change";
    case PeopleColumn.Goals:
      return "Goals";
    case PeopleColumn.HourlyProfile:
      return "Glucose by hour";
    case PeopleColumn.Gmi:
      return "GMI, glucose management indicator";
    case PeopleColumn.Cv:
      return "CV, coefficient of variation";
    case PeopleColumn.Gri:
      return "GRI, Glycemia Risk Index";
    case PeopleColumn.Wear:
      return "Sensor wear";
  }
}
