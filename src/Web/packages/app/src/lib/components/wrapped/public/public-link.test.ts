import { describe, expect, it } from "vitest";
import { WrappedLinkKind, WrappedSlideKind, WrappedUnit, type WrappedPublicLink, type WrappedSlide } from "@nocturne/api-client";
import { CALL_TO_ACTION_KIND, isCallToAction, playableLink, publicSlides, storyOfCard } from "./public-link";

const slides = [
  { kind: WrappedSlideKind.Cover, chapter: "Cover", seconds: 6 },
  { kind: WrappedSlideKind.Coda, chapter: "Coda", seconds: 12 },
] as unknown as WrappedSlide[];

const storyLink: WrappedPublicLink = {
  kind: WrappedLinkKind.Story,
  formatVersion: 1,
  year: 2026,
  story: { year: 2026, slides },
};

const cardLink: WrappedPublicLink = {
  kind: WrappedLinkKind.Card,
  formatVersion: 1,
  year: 2026,
  card: { year: 2026, unit: WrappedUnit.Mmol, hour12: false, rangeLowMgdl: 70, rangeHighMgdl: 180, dayCount: 365, slide: slides[0] },
};

describe("playableLink", () => {
  it("takes a story or a card of a version it knows", () => {
    expect(playableLink(storyLink)).toMatchObject({ kind: WrappedLinkKind.Story, year: 2026, referralLink: null });
    expect(playableLink(cardLink)).toMatchObject({ kind: WrappedLinkKind.Card, year: 2026 });
  });

  it("refuses a version it does not know, or none", () => {
    expect(playableLink({ ...storyLink, formatVersion: 2 })).toBeNull();
    expect(playableLink({ ...storyLink, formatVersion: 0 })).toBeNull();
    expect(playableLink({ ...storyLink, formatVersion: undefined })).toBeNull();
    expect(playableLink(null)).toBeNull();
  });

  it("refuses a link without the payload its kind names", () => {
    expect(playableLink({ ...storyLink, story: undefined })).toBeNull();
    expect(playableLink({ ...storyLink, story: { slides: [] } })).toBeNull();
    expect(playableLink({ ...cardLink, card: undefined })).toBeNull();
    expect(playableLink({ ...storyLink, kind: WrappedLinkKind.Card })).toBeNull();
  });

  it("keeps the referral link, and reads an empty one as none", () => {
    expect(playableLink({ ...storyLink, referralLink: "https://nocturne.run/r/k3x9" })?.referralLink).toBe(
      "https://nocturne.run/r/k3x9",
    );
    expect(playableLink({ ...storyLink, referralLink: "" })?.referralLink).toBeNull();
  });
});

describe("publicSlides", () => {
  it("adds the call to action after the coda only when there is a referral link", () => {
    expect(publicSlides(storyLink.story!, null)).toEqual(slides);

    const withCta = publicSlides(storyLink.story!, "https://nocturne.run/r/k3x9");
    expect(withCta).toHaveLength(3);
    const last = withCta[2]!;
    expect(isCallToAction(last)).toBe(true);
    expect(last).toMatchObject({ kind: CALL_TO_ACTION_KIND, chapter: "Coda", href: "https://nocturne.run/r/k3x9" });
    expect(last.seconds).toBe(Number.POSITIVE_INFINITY);
  });
});

describe("storyOfCard", () => {
  it("holds only what the card carries", () => {
    const story = storyOfCard({ ...cardLink.card!, slide: slides[0]! });
    expect(story).toEqual({
      year: 2026,
      unit: WrappedUnit.Mmol,
      hour12: false,
      rangeLowMgdl: 70,
      rangeHighMgdl: 180,
      slides: [slides[0]],
    });
  });
});
