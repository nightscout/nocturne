/**
 * The names users know the platforms by. Kept apart from the modules, whose adapters no browser can
 * load.
 */
export const PLATFORM_DISPLAY_NAMES = {
  discord: "Discord",
  slack: "Slack",
  telegram: "Telegram",
  whatsapp: "WhatsApp",
  resend: "Resend",
} as const;

const BY_NAME = new Map<string, string>(Object.entries(PLATFORM_DISPLAY_NAMES));

/** The name a user knows the chat platform by, from its adapter name. */
export function platformName(name: string): string {
  return BY_NAME.get(name) ?? name.charAt(0).toUpperCase() + name.slice(1);
}
