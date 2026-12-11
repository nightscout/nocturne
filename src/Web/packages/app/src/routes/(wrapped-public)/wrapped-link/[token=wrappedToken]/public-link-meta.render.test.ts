import { describe, expect, it, vi } from "vitest";
import { render } from "svelte/server";
import {
  WrappedChapter,
  WrappedLinkKind,
  WrappedSlideKind,
  WrappedUnit,
} from "@nocturne/api-client";

vi.mock("water-ui", () => ({ mountPlayer: () => () => {}, AvatarWash: () => {} }));

const { default: Page } = await import("./+page.svelte");

const TOKEN = "0123456789abcdef";
const HOSTILE = `Pump "X" <script>alert(1)</script>`;

function head(link: unknown): string {
  return render(Page, {
    props: {
      data: {
        link,
        token: TOKEN,
        pageUrl: `https://wrapped.nocturne.run/${TOKEN}`,
        previewUrl: `https://wrapped.nocturne.run/${TOKEN}/preview.png`,
      },
    } as never,
  }).head;
}

const meta = (html: string, attr: string, name: string) =>
  html.match(new RegExp(`<meta ${attr}="${name}" content="([^"]*)"`))?.[1];

describe("the public link page's link preview", () => {
  it("names the absolute preview image, its size and the large card", () => {
    const html = head({
      kind: WrappedLinkKind.Story,
      year: 2026,
      referralLink: null,
      story: {
        year: 2026,
        slides: [{ kind: WrappedSlideKind.Cover, chapter: WrappedChapter.Cover, seconds: 5 }],
      },
    });

    expect(meta(html, "property", "og:image")).toBe(
      `https://wrapped.nocturne.run/${TOKEN}/preview.png`
    );
    expect(meta(html, "property", "og:image:width")).toBe("1200");
    expect(meta(html, "property", "og:image:height")).toBe("630");
    expect(meta(html, "name", "twitter:card")).toBe("summary_large_image");
    expect(meta(html, "name", "robots")).toBe("noindex, nofollow, noarchive");
    expect(meta(html, "property", "og:url")).toBe(`https://wrapped.nocturne.run/${TOKEN}`);
  });

  it("escapes the card's words, which can hold a name the person typed", () => {
    const html = head({
      kind: WrappedLinkKind.Card,
      year: 2026,
      referralLink: null,
      card: {
        year: 2026,
        unit: WrappedUnit.Mgdl,
        rangeLowMgdl: 70,
        rangeHighMgdl: 180,
        dayCount: 365,
        slide: {
          kind: WrappedSlideKind.Lineup,
          chapter: WrappedChapter.Crew,
          seconds: 7,
          lineup: { devices: [{ name: HOSTILE }] },
        },
      },
    });

    expect(html).not.toContain("<script>alert(1)</script>");
    expect(meta(html, "property", "og:description")).toContain("Pump &quot;X&quot; &lt;script>");
  });
});
