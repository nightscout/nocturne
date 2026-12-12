import Droplet from "@lucide/svelte/icons/droplet";
import Syringe from "@lucide/svelte/icons/syringe";
import Cpu from "@lucide/svelte/icons/cpu";
import HeartPulse from "@lucide/svelte/icons/heart-pulse";
import Footprints from "@lucide/svelte/icons/footprints";
import Utensils from "@lucide/svelte/icons/utensils";
import FileText from "@lucide/svelte/icons/file-text";
import SlidersHorizontal from "@lucide/svelte/icons/sliders-horizontal";
import Moon from "@lucide/svelte/icons/moon";
import Bell from "@lucide/svelte/icons/bell";
import type { Component } from "svelte";

/**
 * A data category a link can share with someone who has no account. Each maps to one read scope.
 * Which categories a link may carry is the API's answer (`shareableScopes` on the share link, the
 * guest-link scope options); this list only draws them, in the order the scope grids show them.
 */
export const DATA_CATEGORY_SCOPES = [
  "glucose.read",
  "treatments.read",
  "devices.read",
  "therapy.read",
  "alerts.read",
  "heartrate.read",
  "stepcount.read",
  "sleep.read",
  "food.read",
  "reports.read",
] as const;

export type DataCategoryScope = (typeof DATA_CATEGORY_SCOPES)[number];

export interface DataCategory {
  /** The read scope the link holds when this category is shared. */
  readonly scope: DataCategoryScope;
  readonly icon: Component;
}

export const dataCategories: DataCategory[] = [
  {
    scope: "glucose.read",
    icon: Droplet,
  },
  {
    scope: "treatments.read",
    icon: Syringe,
  },
  {
    scope: "devices.read",
    icon: Cpu,
  },
  {
    scope: "therapy.read",
    icon: SlidersHorizontal,
  },
  { scope: "alerts.read", icon: Bell },
  {
    scope: "heartrate.read",
    icon: HeartPulse,
  },
  {
    scope: "stepcount.read",
    icon: Footprints,
  },
  { scope: "sleep.read", icon: Moon },
  {
    scope: "food.read",
    icon: Utensils,
  },
  { scope: "reports.read", icon: FileText },
];

/** The categories among {@link dataCategories} whose scope is in `scopes`, in display order. */
export function categoriesIn(scopes: readonly string[] | undefined): DataCategory[] {
  return dataCategories.filter((c) => scopes?.includes(c.scope));
}
