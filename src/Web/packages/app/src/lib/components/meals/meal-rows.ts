import type { ConnectorFoodEntry, MealEvent } from "#lib/api/index.js";

/** A row of the meals table: a meal, or a logged food that is part of no meal and adds no carbs. */
export type MealRow =
  | { kind: "meal"; meal: MealEvent; mills: number | undefined }
  | { kind: "food"; food: ConnectorFoodEntry; mills: number };

export interface MealsDay {
  date: string;
  displayDate: string;
  rows: MealRow[];
}
