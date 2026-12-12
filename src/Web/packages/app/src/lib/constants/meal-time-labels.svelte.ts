import { getMealIdForTime, type MealId } from "./meal-times";

function mealNames(): Record<MealId, string> {
  return {
    breakfast: "Breakfast",
    lunch: "Lunch",
    snack: "Snack",
    dinner: "Dinner",
    lateNight: "Late Night",
  };
}

/** The name of the meal a date falls in, by time of day. */
export function getMealNameForTime(date: Date): string {
  const id = getMealIdForTime(date);
  return id === undefined ? "Meal" : mealNames()[id];
}
