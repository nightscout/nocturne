import { fromDate } from "@internationalized/date";

/**
 * Meal time constants for determining meal labels based on time of day. These will be refactored
 * later to a configurable backend setting.
 */

export type MealId = "breakfast" | "lunch" | "snack" | "dinner" | "lateNight";

export interface MealTimeRange {
  id: MealId;
  /** Start hour (0-23) */
  startHour: number;
  /** End hour (0-23, exclusive) */
  endHour: number;
}

/** Default meal time ranges based on typical eating schedules. Times are in 24-hour format. */
export const MEAL_TIME_RANGES: MealTimeRange[] = [
  { id: "breakfast", startHour: 5, endHour: 11 },
  { id: "lunch", startHour: 11, endHour: 15 },
  { id: "snack", startHour: 15, endHour: 17 },
  { id: "dinner", startHour: 17, endHour: 21 },
  { id: "lateNight", startHour: 21, endHour: 5 },
];

/** The meal a time falls in by the clock of `timeZone`, or undefined when no range holds it. */
export function getMealIdForTime(date: Date, timeZone: string): MealId | undefined {
  const hour = fromDate(date, timeZone).hour;

  return MEAL_TIME_RANGES.find((range) =>
    // An overnight range (late night, 21 to 5) wraps past midnight.
    range.startHour > range.endHour
      ? hour >= range.startHour || hour < range.endHour
      : hour >= range.startHour && hour < range.endHour
  )?.id;
}
