export const COMPUTERS = ["windows", "macos", "linux"] as const;
export type Computer = (typeof COMPUTERS)[number];

/**
 * The system of the computer that a browser says it runs on. Null for a phone, a tablet and a TV,
 * also where they call themselves a computer: an iPad says that it is a Mac, and Android says Linux
 * when a person asks for the desktop site. Only their touch screen, or their processor, tells.
 */
export function computerOf({
  userAgent,
  platform,
  maxTouchPoints,
}: Pick<Navigator, "userAgent" | "platform" | "maxTouchPoints">): Computer | null {
  if (/Android|iPhone|iPad|iPod|Mobile|Xbox/.test(userAgent)) return null;
  if (userAgent.includes("Windows NT")) return "windows";
  if (userAgent.includes("Macintosh")) return maxTouchPoints > 1 ? null : "macos";
  if (/X11;.*Linux/.test(userAgent)) {
    return maxTouchPoints > 0 && /arm|aarch/i.test(platform) ? null : "linux";
  }
  return null;
}
