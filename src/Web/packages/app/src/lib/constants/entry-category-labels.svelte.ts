import { LOG_CATEGORIES, type LogCategoryId } from "./entry-categories.js";

/** The name the app shows for a category of records. */
export function entryCategoryName(kind: LogCategoryId): string {
  switch (kind) {
    case "bolus":
      return "Insulin";
    case "carbs":
      return "Carbs";
    case "bgCheck":
      return "BG checks";
    case "note":
      return "Notes";
    case "deviceEvent":
      return "Device events";
    case "basalInjection":
      return "Long-acting injection";
    case "override":
      return "Overrides";
    case "temporaryTarget":
      return "Temporary targets";
  }
}

/** The categories whose shown name holds `search`; none for a blank search. */
export function categoriesNamed(search: string): LogCategoryId[] {
  const query = search.trim().toLowerCase();
  if (!query) return [];
  return Object.values(LOG_CATEGORIES)
    .map((category) => category.id)
    .filter((id) => entryCategoryName(id).toLowerCase().includes(query));
}
