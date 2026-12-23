/** The names users know the platforms by. Kept apart from the modules, whose adapters no browser can load. */
export const PLATFORM_DISPLAY_NAMES = {
  discord: "Discord",
  slack: "Slack",
  telegram: "Telegram",
  whatsapp: "WhatsApp",
  resend: "Resend",
} as const;

/** The name a user knows the chat platform by, from its adapter name. */
export function platformName(name: string): string {
  const known: string | undefined = Object.hasOwn(PLATFORM_DISPLAY_NAMES, name)
    ? PLATFORM_DISPLAY_NAMES[name as keyof typeof PLATFORM_DISPLAY_NAMES]
    : undefined;
  return known ?? name.charAt(0).toUpperCase() + name.slice(1);
}
