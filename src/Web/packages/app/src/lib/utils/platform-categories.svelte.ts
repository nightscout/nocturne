// @wc-ignore
const PRODUCT_NAMES: Record<string, string> = {
  "google-health": "Google Health",
  discord: "Discord",
  slack: "Slack",
  telegram: "Telegram",
  whatsapp: "WhatsApp",
};

/** The display name of a platform settings category, or the category itself when it has none. */
export function platformCategoryName(category: string): string {
  if (category === "resend") return "Resend (email)";
  return PRODUCT_NAMES[category] ?? category;
}
