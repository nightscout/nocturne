// What the share dialog and the settings list need to know about public year-in-review links.
import { WrappedLinkKind, type WrappedLinkDto, type WrappedSlideKind } from "@nocturne/api-client";

/** The `code` of a refused create, as `WrappedLinkProblemCodes` names them on the server. */
export const LINK_PROBLEM = {
  notInWindow: "wrapped_not_in_window",
  notEnoughData: "wrapped_not_enough_data",
  historyLimited: "wrapped_history_limited",
  publicShare: "wrapped_public_share",
  noGlucoseAccess: "wrapped_no_glucose_access",
  noTimeZone: "wrapped_no_time_zone",
  tooManyLinks: "wrapped_too_many_links",
  slideNotInStory: "wrapped_slide_not_in_story",
  invalidImage: "wrapped_invalid_image",
  snapshotTooLarge: "wrapped_snapshot_too_large",
} as const;

/** What a link serves: the whole story, or the card of one slide. */
export interface LinkTarget {
  year: number;
  kind: WrappedLinkKind;
  slideKind?: WrappedSlideKind;
}

/** The link to `target` that still works, of those the tenant holds. */
export function liveLinkFor(links: readonly WrappedLinkDto[] | undefined, target: LinkTarget): WrappedLinkDto | null {
  return (
    links?.find(
      (link) =>
        !!link.url &&
        !link.revokedAt &&
        link.year === target.year &&
        link.kind === target.kind &&
        (target.kind === WrappedLinkKind.Story || link.slideKind === target.slideKind),
    ) ?? null
  );
}

/** An image a public link serves, at `https://wrapped.{base}/{token}/{format}.png`. */
export function linkImageUrl(url: string, format: "card" | "preview"): string {
  return `${url.replace(/\/+$/, "")}/${format}.png`;
}

/**
 * The day a link made from the review of `year` stops working: 1 February of the next year, the
 * day after the window closes. The server sets the time; the consent step shows only the day.
 */
export function linkEndDay(year: number): string {
  return `${year + 1}-02-01`;
}
