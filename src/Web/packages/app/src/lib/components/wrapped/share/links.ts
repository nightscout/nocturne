// What the share dialog and the settings list need to know about public year-in-review links.
import {
  WrappedLinkKind,
  WrappedSlideKind,
  type WrappedLinkDto,
  type WrappedLinkSnapshot,
} from "@nocturne/api-client";
import type { PublishedCard } from "./share-card.js";

/** What a link serves: the whole story, or the card of one slide. */
export interface LinkTarget {
  year: number;
  kind: WrappedLinkKind;
  slideKind?: WrappedSlideKind;
}

/**
 * The caller's own link to `target` that still works, of those the tenant holds. A link someone
 * else made is never offered: theirs is made from their view of the story, and they may delete it.
 */
export function liveLinkFor(
  links: readonly WrappedLinkDto[] | undefined,
  target: LinkTarget
): WrappedLinkDto | null {
  return (
    links?.find(
      (link) =>
        link.isMine === true &&
        !!link.url &&
        !link.revokedAt &&
        link.year === target.year &&
        link.kind === target.kind &&
        (target.kind === WrappedLinkKind.Story || link.slideKind === target.slideKind)
    ) ?? null
  );
}

/** An image a public link serves, at `https://wrapped.{base}/{token}/{format}.png`. */
export function linkImageUrl(url: string, format: "card" | "preview"): string {
  return `${url.replace(/\/+$/, "")}/${format}.png`;
}

/**
 * The day a link made from the review of `year` stops working: 1 February of the next year, the day
 * after the window closes. The server sets it at midnight in the site's time zone, so the day is
 * shown from here rather than from `expiresAt`, which a viewer in another zone reads as another
 * day.
 */
export function linkEndDay(year: number): string {
  return `${year + 1}-02-01`;
}

/**
 * What the link to `target` would publish, as the server composed it (`getSnapshot`): the card's
 * slide, or for the whole story the coda whose card it uploads, with the story it is cut from. Null
 * while there is no snapshot or it was refused, and for a slide the snapshot does not have.
 */
export function publishedCard(
  snapshot: WrappedLinkSnapshot | undefined,
  target: LinkTarget
): PublishedCard | null {
  const story = snapshot?.story;
  if (!story || snapshot?.refusal) return null;
  const slide =
    target.kind === WrappedLinkKind.Story
      ? story.slides?.find((s) => s.kind === WrappedSlideKind.Coda)
      : snapshot.card?.slide;
  return slide ? { slide, story } : null;
}
