// A .svelte.ts module so wuchale extracts its strings; it holds no runes.
import type { AlertLevel } from "#lib/utils/severity-style.js";
import { cn } from "#lib/utils/index.js";

/** What a screen reader hears before the value of a pill that shows a warning icon. */
export function alertLevelPrefix(level: AlertLevel): string | null {
  switch (level) {
    case "warn":
      return "Warning:";
    case "hazard":
      return "Hazard:";
    case "urgent":
      return "Urgent:";
    default:
      return null;
  }
}

/** The pill's own shape; PopoverTrigger renders unstyled. */
export function trackerPillClasses(className?: string): string {
  return cn(
    "relative inline-flex flex-col items-start rounded-md px-3 py-1 text-left whitespace-nowrap transition-colors cursor-pointer select-none overflow-hidden hover:bg-accent/50",
    className
  );
}
