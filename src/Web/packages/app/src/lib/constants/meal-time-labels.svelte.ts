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

/** The name of the meal a time falls in by the clock of `timeZone`. */
export function getMealNameForTime(date: Date, timeZone: string): string {
  const id = getMealIdForTime(date, timeZone);
  return id === undefined ? "Meal" : mealNames()[id];
}
