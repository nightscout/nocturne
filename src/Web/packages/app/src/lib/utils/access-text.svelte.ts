import { formatList } from "./formatting.js";

/**
 * What a viewer without `treatments.read` could read as "none was given", for the notes that name
 * it.
 */
export function insulinAndCarbs(): string[] {
  return ["Insulin", "Carbs"];
}

/** The figures of a calendar day that a viewer without `treatments.read` is not served. */
export function dayTreatments(): string[] {
  return [/* @wc-include */ "carbs", /* @wc-include */ "bolus", /* @wc-include */ "basal"];
}

/**
 * What to show where the server left data out for the viewer's access, so that it does not read as
 * "none". `parts` names what was left out, where the rest is shown beside it.
 */
export function notAvailableText(parts: readonly string[] = []): string {
  if (parts.length === 0) return "Not available with your access";
  const names = formatList(parts, "unit");
  return `Not available with your access: ${names}`;
}
