import { describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import {
  WrappedChapter,
  WrappedLinkKind,
  WrappedSlideKind,
  WrappedUnit,
  type WrappedSlide,
  type WrappedStory,
} from "@nocturne/api-client";
import { playableLink, type PlayableLink } from "#lib/components/wrapped/public/public-link.js";

vi.mock("water-ui", async () => {
  const fake = await import("#lib/test-stubs/Watercolour.test-stub.svelte");
  return { mountPlayer: fake.mountPlayer, AvatarWash: fake.default };
});
vi.mock("#lib/components/wrapped/engine/horizon-wash.js", () => ({ horizonScene: () => "{}" }));

import Page from "./+page.svelte";

const TOKEN = "0123456789abcdef";
const REFERRAL = "https://nocturne.run/r/k3x9m2pq7z";

const readings: WrappedSlide = {
  kind: WrappedSlideKind.Readings,
  chapter: WrappedChapter.Numbers,
  seconds: 7,
  readings: { count: 104812 },
};

const story: WrappedStory = {
  year: 2026,
  final: true,
  unit: WrappedUnit.Mgdl,
  hour12: false,
  rangeLowMgdl: 70,
  rangeHighMgdl: 180,
  dots: Array.from({ length: 12 }, (_, i) => ({ day: i, minute: 300, mgdl: 100 + i })),
  days: Array.from({ length: 12 }, (_, i) => ({
    day: i,
    date: `2026-01-${String(i + 1).padStart(2, "0")}`,
    tirPercent: 80,
    coverage: 1,
  })),
  slides: [
    {
      kind: WrappedSlideKind.Cover,
      chapter: WrappedChapter.Cover,
      seconds: 10,
      cover: { chapters: [WrappedChapter.Crew] },
    },
    {
      kind: WrappedSlideKind.Crew,
      chapter: WrappedChapter.Crew,
      seconds: 8,
      crew: { total: 3, people: [], alerts: 12 },
    },
    {
      kind: WrappedSlideKind.Coda,
      chapter: WrappedChapter.Coda,
      seconds: 30,
      coda: { tirPercent: 72, readings: 104812, headlines: [] },
    },
  ],
};

async function renderLink(link: PlayableLink) {
  return render(Page, {
    data: {
      link,
      token: TOKEN,
      pageUrl: `https://wrapped.nocturne.run/${TOKEN}`,
      previewUrl: `https://wrapped.nocturne.run/${TOKEN}/preview.png`,
    },
  } as never);
}

const next = async (times: number) => {
  for (let i = 0; i < times; i++) await userEvent.keyboard("{ArrowRight}");
};

describe("the public story", () => {
  it("is labelled as a shared year in review, with no share and no close", async () => {
    await renderLink({ kind: WrappedLinkKind.Story, year: 2026, story, referralLink: null });

    await expect
      .element(page.getByRole("main", { name: "A shared year in review" }))
      .toBeInTheDocument();
    await expect.element(page.getByText("A shared year in review")).toBeVisible();
    expect(page.getByRole("button", { name: "Share this slide" }).query()).toBeNull();
    expect(page.getByRole("link", { name: "Close" }).query()).toBeNull();
  });

  it("shows the crew as a count, with no names", async () => {
    await renderLink({ kind: WrappedLinkKind.Story, year: 2026, story, referralLink: null });
    await next(2);

    await expect.element(page.getByText("3 people")).toBeVisible();
    await expect
      .element(page.getByText("You did not do this alone.", { exact: false }))
      .toBeVisible();
    expect(document.querySelector("ul.people")).toBeNull();
  });

  it("names nobody on the crew slide, even when the published story carries names", async () => {
    const named: WrappedStory = {
      ...story,
      slides: story.slides!.map((s) =>
        s.kind === WrappedSlideKind.Crew
          ? {
              ...s,
              crew: {
                total: 3,
                people: [{ name: "Alex Rivers" }, { name: "Sam Lee" }],
                alerts: 12,
                hero: { name: "Alex Rivers", times: 9, medianSeconds: 40 },
              },
            }
          : s
      ),
    };
    await renderLink(
      playableLink({ kind: WrappedLinkKind.Story, formatVersion: 1, year: 2026, story: named })!
    );
    await next(2);

    await expect.element(page.getByText("3 people")).toBeVisible();
    expect(document.body.textContent).not.toMatch(/Alex Rivers|Sam Lee/);
    expect(page.getByText("answered", { exact: false }).query()).toBeNull();
  });

  it("ends on a call to action that links to the referral, after the coda", async () => {
    await renderLink({ kind: WrappedLinkKind.Story, year: 2026, story, referralLink: REFERRAL });
    await next(4);

    await expect
      .element(page.getByRole("heading", { name: "Make your own year in review" }))
      .toBeVisible();
    await expect
      .element(page.getByRole("link", { name: "Get Nocturne" }))
      .toHaveAttribute("href", REFERRAL);
  });

  it("ends on the coda when there is no referral link", async () => {
    await renderLink({ kind: WrappedLinkKind.Story, year: 2026, story, referralLink: null });
    await next(6);

    expect(page.getByRole("link", { name: "Get Nocturne" }).query()).toBeNull();
    expect(page.getByText("Make your own year in review").query()).toBeNull();
  });
});

describe("the public card", () => {
  const card = {
    year: 2026,
    unit: WrappedUnit.Mgdl,
    hour12: false,
    rangeLowMgdl: 70,
    rangeHighMgdl: 180,
    dayCount: 365,
    slide: readings,
  };

  it("shows the card image with its words as the alternative text", async () => {
    await renderLink({ kind: WrappedLinkKind.Card, year: 2026, card, referralLink: null });

    const image = page.getByRole("img", { name: /glucose readings/ });
    await expect.element(image).toHaveAttribute("src", `/${TOKEN}/card.png`);
    await expect.element(page.getByText("A shared year in review")).toBeVisible();
    expect(page.getByRole("link", { name: "Get Nocturne" }).query()).toBeNull();
  });

  it("shows the logo the app shows on a dark background, on the page's dark background", async () => {
    const wasDark = document.documentElement.classList.contains("dark");
    document.documentElement.classList.add("dark");
    await renderLink({ kind: WrappedLinkKind.Card, year: 2026, card, referralLink: null });

    const shown = [...document.querySelectorAll<HTMLImageElement>('img[src^="/logos/"]')].filter(
      (img) => getComputedStyle(img).display !== "none"
    );
    document.documentElement.classList.toggle("dark", wasDark);
    expect(shown.map((img) => new URL(img.src).pathname)).toEqual(["/logos/nocturne.png"]);
  });

  it("shows the call to action under the card only with a referral link", async () => {
    await renderLink({ kind: WrappedLinkKind.Card, year: 2026, card, referralLink: REFERRAL });

    await expect
      .element(page.getByRole("link", { name: "Get Nocturne" }))
      .toHaveAttribute("href", REFERRAL);
  });
});
