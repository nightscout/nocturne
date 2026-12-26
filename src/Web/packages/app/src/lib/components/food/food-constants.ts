import type { Food } from "#lib/api/index.js";

/** Standard food measurement units */
export const FOOD_UNITS = ["g", "ml", "pcs", "oz", "serving"] as const;
export type FoodUnit = (typeof FOOD_UNITS)[number];

/** Glycemic index: 1 low, 2 medium, 3 high. */
export type GiValue = 1 | 2 | 3;

/** Category name to its subcategory names, as the category combobox reads it. */
export type FoodCategoryMap = Record<string, Record<string, boolean>>;

export function foodCategoryMap(foods: Food[]): FoodCategoryMap {
  const map: FoodCategoryMap = {};
  for (const food of foods) {
    if (!food.category) continue;
    map[food.category] ??= {};
    if (food.subcategory) map[food.category][food.subcategory] = true;
  }
  return map;
}

/** What a food is and what it contains. */
const COPIED_FIELDS = [
  "type",
  "name",
  "category",
  "subcategory",
  "portion",
  "unit",
  "carbs",
  "fat",
  "protein",
  "energy",
  "gi",
] as const satisfies readonly (keyof Food)[];

/**
 * A food to create from another, without the source's identity, visibility or quickpick list, and
 * without the fields of the app that uploaded it. The API reads a 0 in the carbs or the portion of a
 * new food as typed, so one that `source`, the food before the edit, already showed is left out: it
 * can stand for an amount nobody knows.
 */
export function newFoodFrom(food: Food, source?: Food | null): Food {
  const untyped = (field: (typeof COPIED_FIELDS)[number]) =>
    (field === "carbs" || field === "portion") && food[field] === 0 && source?.[field] === 0;
  return Object.fromEntries(
    COPIED_FIELDS.filter((field) => field in food && !untyped(field)).map((field) => [
      field,
      food[field],
    ])
  );
}

/** Default portion size for new foods */
export const DEFAULT_PORTION = 100;

/** Default unit for new foods */
export const DEFAULT_UNIT = "g";

/** Default GI for new foods (Medium) */
export const DEFAULT_GI: GiValue = 2;

/**
 * Scale macronutrients based on portion ratio.
 *
 * If a food is defined with 4 servings but the user wants 1 serving, all macros should be divided
 * by 4.
 *
 * @param basePortion - The portion size defined in the food record
 * @param selectedPortion - The portion size the user wants
 * @param macroValue - The macro value at the base portion
 * @returns The scaled macro value
 */
export function scaleMacro(
  basePortion: number,
  selectedPortion: number,
  macroValue: number
): number {
  if (basePortion <= 0 || selectedPortion <= 0) return 0;
  return (macroValue / basePortion) * selectedPortion;
}

/** Scale all macronutrients for a food based on portion ratio */
export function scaleAllMacros(
  basePortion: number,
  selectedPortion: number,
  macros: { carbs: number; fat: number; protein: number; energy: number }
): { carbs: number; fat: number; protein: number; energy: number } {
  return {
    carbs: scaleMacro(basePortion, selectedPortion, macros.carbs),
    fat: scaleMacro(basePortion, selectedPortion, macros.fat),
    protein: scaleMacro(basePortion, selectedPortion, macros.protein),
    energy: scaleMacro(basePortion, selectedPortion, macros.energy),
  };
}

/** Format a macro value for display (rounds to 1 decimal place) */
export function formatMacro(value: number): string {
  return value.toFixed(1);
}
