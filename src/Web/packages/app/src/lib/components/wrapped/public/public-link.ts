// What the public player needs of a published link, in a plain module so its ids stay out of the
// translation catalog.
import {
  WrappedLinkKind,
  type WrappedPublicCard,
  type WrappedPublicLink,
  type WrappedSlide,
  type WrappedStory,
} from "@nocturne/api-client";
import type { SlideEntry, StorySlide } from "../engine/story.js";

/** The snapshot shapes this player knows. A link of any other version shows as not working. */
export const PLAYABLE_FORMAT_VERSIONS: readonly number[] = [1];

/** The slide the public player adds after the coda when the link carries a referral link. */
export const CALL_TO_ACTION_KIND = "CallToAction";

export interface CallToActionSlide extends StorySlide {
  kind: typeof CALL_TO_ACTION_KIND;
  chapter: "Coda";
  seconds: number;
  href: string;
}

export type PublicSlide = WrappedSlide | CallToActionSlide;

/** A link this player can show: a known version with the payload its kind names. */
export type PlayableLink =
  | { kind: WrappedLinkKind.Story; year: number; story: WrappedStory; referralLink: string | null }
  | {
      kind: WrappedLinkKind.Card;
      year: number;
      card: WrappedPublicCard & { slide: WrappedSlide };
      referralLink: string | null;
    };

/** The link as this player shows it, or null when its version or payload is not one it knows. */
export function playableLink(link: WrappedPublicLink | null | undefined): PlayableLink | null {
  if (
    !link ||
    link.formatVersion === undefined ||
    !PLAYABLE_FORMAT_VERSIONS.includes(link.formatVersion)
  ) {
    return null;
  }
  const referralLink = httpsOrNull(link.referralLink);
  if (link.kind === WrappedLinkKind.Story && link.story?.slides?.length) {
    const story = { ...link.story, slides: link.story.slides.map(withoutNames) };
    return {
      kind: WrappedLinkKind.Story,
      year: link.year ?? link.story.year ?? 0,
      story,
      referralLink,
    };
  }
  const card = link.card;
  if (link.kind === WrappedLinkKind.Card && card?.slide) {
    return {
      kind: WrappedLinkKind.Card,
      year: link.year ?? card.year ?? 0,
      card: { ...card, slide: withoutNames(card.slide) },
      referralLink,
    };
  }
  return null;
}

/** The referral link when it is an https address; any other scheme gives no call to action. */
function httpsOrNull(value: string | null | undefined): string | null {
  if (!value || !URL.canParse(value)) return null;
  return new URL(value).protocol === "https:" ? value : null;
}

/**
 * A slide with no person's name in it. The crew keeps its counts and loses the people and the alert
 * hero, so the page data a stranger loads names nobody even if the API sent a name.
 */
function withoutNames(slide: WrappedSlide): WrappedSlide {
  if (!slide.crew) return slide;
  const { people, total, alerts } = slide.crew;
  return {
    ...slide,
    crew: { total: Math.max(total ?? 0, people?.length ?? 0), alerts, people: [] },
  };
}

export function isCallToAction(slide: PublicSlide): slide is CallToActionSlide {
  return slide.kind === CALL_TO_ACTION_KIND;
}

/**
 * Whether an entry holds one of the story's own slides. Narrows in place: a slide keys on the
 * entry's identity.
 */
export function isStoryEntry(entry: SlideEntry<PublicSlide>): entry is SlideEntry<WrappedSlide> {
  return !isCallToAction(entry.slide);
}

/**
 * The story's slides, with the call to action after the last one when there is a referral link. It
 * never times out: the viewer leaves it, the story does not.
 */
export function publicSlides(story: WrappedStory, referralLink: string | null): PublicSlide[] {
  const slides: PublicSlide[] = [...(story.slides ?? [])];
  if (referralLink) {
    slides.push({
      kind: CALL_TO_ACTION_KIND,
      chapter: "Coda",
      seconds: Number.POSITIVE_INFINITY,
      href: referralLink,
    });
  }
  return slides;
}

/** The story around a card, holding only what the card carries, for the card's words. */
export function storyOfCard(card: WrappedPublicCard & { slide: WrappedSlide }): WrappedStory {
  return {
    year: card.year,
    unit: card.unit,
    hour12: card.hour12,
    rangeLowMgdl: card.rangeLowMgdl,
    rangeHighMgdl: card.rangeHighMgdl,
    slides: [card.slide],
  };
}
