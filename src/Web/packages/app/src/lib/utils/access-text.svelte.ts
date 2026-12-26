import { formatList } from "./formatting.js";

/**
 * What to show where the server left data out for the viewer's access, so that it does not read as
 * "none". `parts` names what was left out, where the rest is shown beside it.
 */
export function notAvailableText(parts: readonly string[] = []): string {
  if (parts.length === 0) return "Not available with your access";
  const names = formatList(parts, "unit");
  return `Not available with your access: ${names}`;
}
