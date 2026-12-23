import { PLATFORM_DISPLAY_NAMES } from "@nocturne/bot/platform-names";

const DISPLAY_NAMES: Record<string, string> = {
  ...PLATFORM_DISPLAY_NAMES,
  "google-health": "Google Health",
  resend: "Resend (email)",
};

/** The display name of a platform settings category, or the category itself when it has none. */
export function platformCategoryName(category: string): string {
  return DISPLAY_NAMES[category] ?? category;
}
