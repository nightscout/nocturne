import { ENTRY_CATEGORIES, type EntryCategoryId } from "./entry-categories.js";

/** The name the app shows for an entry category. */
export function entryCategoryName(kind: EntryCategoryId): string {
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
  }
}

/** The categories whose shown name holds `search`; none for a blank search. */
export function categoriesNamed(search: string): EntryCategoryId[] {
  const query = search.trim().toLowerCase();
  if (!query) return [];
  return Object.values(ENTRY_CATEGORIES)
    .map((category) => category.id)
    .filter((id) => entryCategoryName(id).toLowerCase().includes(query));
}
