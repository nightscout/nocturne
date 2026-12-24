/**
 * Why a dialog holds a save. An amount that nobody entered is never saved: the API reads a missing
 * one as 0, which records a dose, carbs or a glucose that nobody gave. A 0 that was typed is an
 * amount, except for an injection, which the API takes only above 0.
 */
import type { EntryRecord } from "#lib/constants/entry-categories.js";
import type { NumberFields } from "./number-fields";

export const isEntered = (value: unknown) => value != null && value !== "";

/** Whether a record is of a kind that has an amount, and has none. */
export function lacksAmount(record: EntryRecord): boolean {
  switch (record.kind) {
    case "bolus":
      return !isEntered(record.data.insulin);
    case "carbs":
      return !isEntered(record.data.carbs);
    case "bgCheck":
      return !isEntered(record.data.glucose);
    case "basalInjection":
      return !(isEntered(record.data.units) && Number(record.data.units) > 0);
    default:
      return false;
  }
}

/** Why a record without its amount is held, or undefined when it has one or needs none. */
export function missingAmountReason(record: EntryRecord, stored: boolean): string | undefined {
  if (!lacksAmount(record)) return undefined;
  if (record.kind === "basalInjection" && isEntered(record.data.units)) {
    return "Enter more than 0 units for this injection.";
  }
  if (stored) return "This record is stored with an amount. You cannot save it without one.";
  switch (record.kind) {
    case "bolus":
      return "Enter the insulin for this bolus. You cannot save it without an amount.";
    case "carbs":
      return "Enter the carbs for this entry. You cannot save it without an amount.";
    case "bgCheck":
      return "Enter the glucose for this BG check. You cannot save it without a value.";
    case "basalInjection":
      return "Enter the units for this injection. You cannot save it without an amount.";
    default:
      return undefined;
  }
}

/** Why a food is held whose amount, in portions or in grams of carbs, is not entered. */
export function missingFoodAmount(amount: number | null): string | undefined {
  return amount === null
    ? "Enter how much you ate. You cannot save this food without an amount."
    : undefined;
}

/** What is wrong with the numbers in the fields, one text for each field. Empty when all are good. */
function numberFieldReasons(fields: NumberFields | undefined): string[] {
  if (!fields) return [];
  return [
    ...fields.unreadable.map(
      (label) => `Nocturne cannot read the number in ${label}. Enter it again.`
    ),
    ...fields.outOfRange.map(({ label, min, max }) =>
      max
        ? `Enter a number from ${min} to ${max} in ${label}.`
        : `Enter ${min} or more in ${label}.`
    ),
    ...fields.fractions.map((label) => `Enter a whole number in ${label}.`),
  ];
}

/** Every reason to hold a save, one text for each. The missing amount waits for readable numbers. */
export function holdReasons(
  fields: NumberFields | undefined,
  missing: string | undefined
): string[] {
  const reasons = numberFieldReasons(fields);
  if (reasons.length === 0 && missing) return [missing];
  return reasons;
}
