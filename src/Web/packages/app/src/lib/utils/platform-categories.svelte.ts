import { PLATFORM_DISPLAY_NAMES } from "@nocturne/bot/platform-names";

// @wc-ignore
const PRODUCT_NAMES: Record<string, string> = {
  ...PLATFORM_DISPLAY_NAMES,
  "google-health": "Google Health",
};

/** The display name of a platform settings category, or the category itself when it has none. */
export function platformCategoryName(category: string): string {
  if (category === "resend") return "Resend (email)";
  return PRODUCT_NAMES[category] ?? category;
}
