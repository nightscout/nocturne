import cards from "./social-cards.json";
import type { SitePage } from "./pages.js";

/** What `scripts/social-images` last drew for each page. A page whose text moved on is drawn again. */
export type SocialCard = { heading: string; line?: string; alt: string };

export const SOCIAL_CARDS: Record<string, SocialCard> = cards;

export const SOCIAL_IMAGE_SIZE = { width: 1200, height: 630 };

/** Where a page's card is written and served, below the site's base path. */
export function socialImagePath(path: string): string {
  return `/og${path === "/" ? "/home" : path}.png`;
}

/** The words on a page's card: its name and, below it, the section it is in. */
export function cardText(page: SitePage): Omit<SocialCard, "alt"> {
  const line = page.kind === "home" ? "Works with your Nightscout apps" : page.section?.title;
  return { heading: page.heading, ...(line && { line }) };
}

/** A post can be published from the studio with no card of its own, and then shows the blog's. */
export function socialImage(page: SitePage): { path: string; alt?: string } {
  if (page.image) return { path: page.image };
  const drawn = page.kind === "post" && !SOCIAL_CARDS[page.path] ? "/blog" : page.path;
  return { path: socialImagePath(drawn), alt: SOCIAL_CARDS[drawn]?.alt };
}
