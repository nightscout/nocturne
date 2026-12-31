import type { ResolvedPathname } from "$app/types";
import { PRODUCTS, type Product, type ProductId, type Role } from "./products.js";

export interface ProductGuide {
  readonly name: string;
  readonly href: ResolvedPathname;
}

export type GuideGroup = "sources" | "views" | "alerts";

const GROUP_OF: Readonly<Record<Role, GuideGroup>> = {
  account: "sources",
  app: "sources",
  extra: "sources",
  view: "views",
  alert: "alerts",
};

/** The quick start sends a person to the setup of the app, and explains no product. */
const GENERAL = "/docs/getting-started";

/**
 * The page that these link to helps with a step, but does not explain the product, or is the guide
 * of another product.
 */
export const WITHOUT_A_GUIDE: readonly ProductId[] = [
  "myfitnesspal",
  "school-account",
  "phone-browser",
  "sugarmate",
  "sugarpixel",
  "nightwatch",
];

const isPage = (link: Product["links"][number]): link is ResolvedPathname => link.startsWith("/");

/**
 * The products that have a full guide in the docs, for a person who wants to read and not to
 * answer.
 */
export function productGuides(): Readonly<Record<GuideGroup, readonly ProductGuide[]>> {
  const groups: Record<GuideGroup, ProductGuide[]> = { sources: [], views: [], alerts: [] };
  for (const { id, name, role, links } of PRODUCTS) {
    const href = links.filter(isPage).find((link) => link !== GENERAL);
    if (href && !WITHOUT_A_GUIDE.includes(id)) groups[GROUP_OF[role]].push({ name, href });
  }
  return groups;
}
