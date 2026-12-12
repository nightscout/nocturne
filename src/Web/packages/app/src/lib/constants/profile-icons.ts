import { oneOfOr } from "#lib/utils/type-guards.js";

/**
 * Profile Icon Constants
 *
 * Available icons for profile customization, using Lucide icon names
 */

export const PROFILE_ICON_IDS = [
  "user",
  "user-circle",
  "heart",
  "heart-pulse",
  "activity",
  "syringe",
  "pill",
  "droplet",
  "target",
  "sun",
  "moon",
  "sunrise",
  "sunset",
  "dumbbell",
  "bike",
  "footprints",
  "utensils",
  "coffee",
  "cake",
  "baby",
  "briefcase",
  "home",
  "plane",
  "zap",
  "shield",
  "star",
  "sparkles",
  "clock",
  "calendar",
  "trending-up",
] as const;

export type ProfileIconId = (typeof PROFILE_ICON_IDS)[number];

/** A stored icon id read as an icon the picker offers; the default icon when it is not one. */
export function profileIconIdOf(stored: string): ProfileIconId {
  return oneOfOr(PROFILE_ICON_IDS, stored, "user");
}

/** Units options for blood glucose: the stored value and the symbol shown. */
export const BG_UNITS = [
  { value: "mg/dL", symbol: "mg/dL" },
  { value: "mmol", symbol: "mmol/L" },
] as const;
