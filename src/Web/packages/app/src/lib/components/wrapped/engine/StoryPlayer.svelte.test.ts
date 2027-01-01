import { createRawSnippet, tick } from "svelte";
import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { describe, expect, it, vi } from "vitest";
import type { SlideEntry, StorySlide } from "./story.js";

import { CHAPTERS } from "./chapters.js";
import StoryPlayer from "./StoryPlayer.svelte";
import { plot, registry } from "./dot-field.svelte.js";
import { forceColors, painted, still } from "#lib/test-utils/forced-colors.js";

interface TestSlide {
  kind: string;
  chapter: string;
  seconds: number;
}

const kindOf = (entry: SlideEntry<StorySlide>) => (entry.slide as TestSlide).kind;

const slide_snippet = createRawSnippet((entry: () => SlideEntry<StorySlide>) => ({
  render: () => `<div style="position:absolute;inset:0"><p>Slide ${kindOf(entry())}</p></div>`,
}));

const linked_snippet = createRawSnippet((entry: () => SlideEntry<StorySlide>) => ({
  render: () => `<div><p>Slide ${kindOf(entry())}</p><a href="#more">More about it</a></div>`,
}));

/** A slide whose box names its formation through `plot`, as every chart slide does. */
const plotted_snippet = createRawSnippet((entry: () => SlideEntry<StorySlide>) => ({
  render: () => `<div style="position:absolute;inset:0"><p>Slide ${kindOf(entry())}</p></div>`,
  setup: (el) => plot(el as HTMLElement, { slide: entry(), build: () => [] }).destroy,
}));

const story: TestSlide[] = [
  { kind: "cover", chapter: "Cover", seconds: 10 },
  { kind: "readings", chapter: "Numbers", seconds: 10 },
  { kind: "kit", chapter: "Numbers", seconds: 10 },
  { kind: "coda", chapter: "Coda", seconds: 30 },
];

async function player(
  props: Partial<{
    slides: TestSlide[];
    paused: boolean;
    index: number;
    slide: typeof slide_snippet;
  }> = {}
) {
  return render(StoryPlayer, {
    slides: story,
    year: 2026,
    dots: [
      { day: 0, minute: 300, mgdl: 110 },
      { day: 1, minute: 700, mgdl: 160 },
    ],
    days: 365,
    rangeLowMgdl: 70,
    rangeHighMgdl: 180,
    slide: slide_snippet,
    ...props,
  });
}

describe("StoryPlayer", () => {
  it("opens on the first slide", async () => {
    await player();

    await expect.element(page.getByText("Slide cover")).toBeVisible();
    await expect.element(page.getByRole("region", { name: "Your year" })).toBeInTheDocument();
  });

  it("titles the Crew chapter by the story: the crew, or the setup alone", async () => {
    const alone: TestSlide[] = [
      { kind: "cover", chapter: "Cover", seconds: 10 },
      { kind: "lineup", chapter: "Crew", seconds: 10 },
    ];
    const shown = await player({ slides: alone, index: 1, paused: true });
    await expect.element(page.getByRole("heading", { name: "Your setup" })).toBeVisible();
    await expect.element(page.getByRole("region", { name: "Your setup" })).toBeInTheDocument();
    shown.unmount();

    await player({
      slides: [alone[0]!, { kind: "crew", chapter: "Crew", seconds: 10 }, alone[1]!],
      index: 1,
      paused: true,
    });
    await expect.element(page.getByRole("heading", { name: "Your crew" })).toBeVisible();
  });

  it("puts a chapter card where the chapter changes, then the chapter's slides", async () => {
    await player();
    await expect.element(page.getByText("Slide cover")).toBeVisible();

    await userEvent.keyboard("{ArrowRight}");
    await expect.element(page.getByRole("heading", { name: "The year in numbers" })).toBeVisible();

    await userEvent.keyboard("{ArrowRight}");
    await expect.element(page.getByText("Slide readings")).toBeVisible();

    await userEvent.keyboard("{ArrowRight}");
    await expect.element(page.getByText("Slide kit")).toBeVisible();
  });

  it("puts no card before the coda", async () => {
    await player({ index: 3 });
    await expect.element(page.getByText("Slide kit")).toBeVisible();

    await userEvent.keyboard("{ArrowRight}");
    await expect.element(page.getByText("Slide coda")).toBeVisible();
  });

  it("goes back with the left arrow and the previous slide button", async () => {
    await player({ index: 2 });
    await expect.element(page.getByText("Slide readings")).toBeVisible();

    await userEvent.keyboard("{ArrowLeft}");
    await expect.element(page.getByRole("heading", { name: "The year in numbers" })).toBeVisible();

    // The button shows only under keyboard focus, so a keyboard presses it.
    (page.getByRole("button", { name: "Previous slide" }).element() as HTMLElement).focus();
    await userEvent.keyboard("{Enter}");
    await expect.element(page.getByText("Slide cover")).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Previous slide" })).toBeDisabled();
  });

  it("moves on with a tap on the right and back with a tap on the left", async () => {
    await player({ index: 2 });
    await expect.element(page.getByText("Slide readings")).toBeVisible();

    // The slide's text fills the stage's width, so a position on it is a position on the stage.
    await page.getByText("Slide readings").click({ position: { x: 300, y: 4 } });
    await expect.element(page.getByText("Slide kit")).toBeVisible();

    await page.getByText("Slide kit").click({ position: { x: 4, y: 4 } });
    await expect.element(page.getByText("Slide readings")).toBeVisible();
  });

  it("moves on by itself after a slide's seconds", async () => {
    await player({
      slides: [
        { kind: "cover", chapter: "Cover", seconds: 0.2 },
        { kind: "coda", chapter: "Coda", seconds: 30 },
      ],
    });

    await expect.element(page.getByText("Slide coda")).toBeVisible();
  });

  it("stays on a slide while paused, and space plays it again", async () => {
    await player({
      paused: true,
      slides: [
        { kind: "cover", chapter: "Cover", seconds: 0.2 },
        { kind: "coda", chapter: "Coda", seconds: 30 },
      ],
    });
    await expect.element(page.getByRole("button", { name: "Play" })).toBeVisible();
    await new Promise((done) => setTimeout(done, 600));
    await expect.element(page.getByText("Slide cover")).toBeVisible();

    await userEvent.keyboard(" ");
    await expect.element(page.getByRole("button", { name: "Pause" })).toBeVisible();
    await expect.element(page.getByText("Slide coda")).toBeVisible();
  });

  it("pauses with space and with the pause button", async () => {
    await player();
    await expect.element(page.getByRole("button", { name: "Pause" })).toBeVisible();

    await userEvent.keyboard(" ");
    await expect.element(page.getByRole("button", { name: "Play" })).toBeVisible();

    await page.getByRole("button", { name: "Play" }).click();
    await expect.element(page.getByRole("button", { name: "Pause" })).toBeVisible();
  });

  /** Whether the element draws a focus frame. */
  const framed = (el: Element) => {
    const { outlineStyle, outlineWidth } = getComputedStyle(el);
    return outlineStyle !== "none" && parseFloat(outlineWidth) > 0;
  };

  it("draws no frame around the story or a slide that takes the focus", async () => {
    await player({ index: 2 });
    const main = page.getByRole("main").element() as HTMLElement;
    await expect.element(page.getByRole("main")).toHaveFocus();
    // A key first, so the browser shows where a script puts the focus.
    await userEvent.keyboard("{Shift}");
    main.blur();
    main.focus();
    expect(main.matches(":focus-visible")).toBe(true);
    expect(framed(main)).toBe(false);

    const slide = () => page.getByRole("region").last();
    (slide().element() as HTMLElement).focus();
    await userEvent.keyboard("{ArrowRight}");
    await expect.element(page.getByText("Slide kit")).toBeVisible();
    await expect.poll(() => document.activeElement?.textContent).toContain("Slide kit");
    expect(document.activeElement!.matches(":focus-visible")).toBe(true);
    expect(framed(document.activeElement!)).toBe(false);
  });

  it("keeps the focus ring of a button and a link for the keyboard", async () => {
    await player({ slide: linked_snippet, paused: true });
    await expect.element(page.getByRole("link", { name: "More about it" })).toBeVisible();

    for (const control of [
      page.getByRole("button", { name: "Play" }),
      page.getByRole("link", { name: "Close" }),
      page.getByRole("link", { name: "More about it" }),
    ]) {
      for (let i = 0; i < 8 && document.activeElement !== control.element(); i++)
        await userEvent.keyboard("{Tab}");
      await expect.element(control).toHaveFocus();
      expect(framed(control.element())).toBe(true);
    }
  });

  it("keeps the focus ring of a menu item, which a script gives the focus", async () => {
    await player();
    const item = document.createElement("div");
    item.tabIndex = -1;
    document.querySelector(".wrapped-story")!.append(item);
    await userEvent.keyboard("{Shift}");
    item.focus();
    expect(item.matches(":focus-visible")).toBe(true);
    // The browser draws a ring of its own where the story draws none.
    expect(getComputedStyle(item).outlineStyle).toBe("solid");
  });

  it.each([
    ["forward", 0, "{ArrowRight}", "Cover", "Coda"],
    ["back", 1, "{ArrowLeft}", "Coda", "Cover"],
  ] as const)(
    "keeps the colors of a slide's own chapter while it leaves %s",
    async (_way, index, key, from, to) => {
      const words = createRawSnippet((entry: () => SlideEntry<StorySlide>) => ({
        render: () => `<div class="slide-body"><p>Slide <em>${kindOf(entry())}</em></p></div>`,
      }));
      await player({
        slide: words,
        paused: true,
        index,
        slides: [
          { kind: "one", chapter: "Cover", seconds: 10 },
          { kind: "two", chapter: "Coda", seconds: 10 },
        ],
      });
      const slides = () => [...document.querySelectorAll<HTMLElement>("[data-story-slide]")];
      await expect.poll(() => slides()).toHaveLength(1);
      const leaving = slides()[0]!;
      const accent = (el: Element) => getComputedStyle(el).getPropertyValue("--chapter-accent");
      const probe = leaving.querySelector("em")!;
      expect(accent(leaving)).toBe(CHAPTERS[from].accent);
      const before = { color: getComputedStyle(probe).color, sky: leaving.dataset.sky };

      await userEvent.keyboard(key);
      let faded = 0;
      while (leaving.isConnected) {
        const { opacity } = getComputedStyle(leaving);
        if (Number(opacity) < 1) faded++;
        expect(accent(leaving)).toBe(CHAPTERS[from].accent);
        expect(leaving.dataset.sky).toBe(before.sky);
        expect(getComputedStyle(probe).color).toBe(before.color);
        await new Promise((done) => requestAnimationFrame(done));
      }
      expect(faded).toBeGreaterThan(2);
      expect(accent(slides()[0]!)).toBe(CHAPTERS[to].accent);
    }
  );

  it.each([
    ["other colors", false, 248, 1],
    ["a light palette", "light", 0, 0.5],
    ["a dark palette", "dark", 255, 1],
  ] as const)(
    "draws its dots and their keys in colors that show with %s",
    async (_, palette, white, share) => {
      const key = (x: number, color: string) =>
        `<i class="color-key" style="position:absolute;left:${x - 10}px;top:300px;width:20px;height:20px;background:var(${color})"></i>`;
      const plotted: typeof slide_snippet = createRawSnippet(
        (entry: () => SlideEntry<StorySlide>) => ({
          render: () =>
            `<div style="position:fixed;inset:0">${key(60, "--story-ink")}${key(120, "--drawn-accent")}</div>`,
          setup: (el) =>
            plot(el as HTMLElement, {
              slide: entry(),
              build: ({ dots }) =>
                dots.map((_, i) => ({
                  x: 220 + i * 60,
                  y: 310,
                  r: 8,
                  c: i ? "accent" : "white",
                  a: 1,
                })),
            }).destroy,
        })
      );
      const accent = CHAPTERS[story[1]!.chapter as keyof typeof CHAPTERS].accent;
      const red = Math.round(parseInt(accent.slice(1, 3), 16) * share);
      document.head.append(still);
      await forceColors(palette);
      try {
        await player({ index: 2, slide: plotted });
        await expect
          .poll(
            async () => {
              const image = await painted();
              return [60, 120, 220, 280].map((x) => image.data[(310 * image.width + x) * 4]);
            },
            { timeout: 6_000 }
          )
          .toEqual([white, red, white, red]);
      } finally {
        still.remove();
        await forceColors(false);
      }
    }
  );

  it("pushes the dots away from the mouse, further while pressed, and a click still moves on", async () => {
    let drawn: number[] = [];
    vi.spyOn(CanvasRenderingContext2D.prototype, "clearRect").mockImplementation(() => {
      drawn = [];
    });
    vi.spyOn(CanvasRenderingContext2D.prototype, "arc").mockImplementation((x) => {
      drawn.push(x);
    });
    /** How far the dots of the chart are from the place it gives them. */
    const pushed = () =>
      drawn.length > 0 ? Math.max(...drawn.map((x) => Math.abs(x - 220))) : Infinity;
    const at_220: typeof slide_snippet = createRawSnippet(
      (entry: () => SlideEntry<StorySlide>) => ({
        render: () => `<div style="position:fixed;inset:0"><p>Slide ${kindOf(entry())}</p></div>`,
        setup: (el) =>
          plot(el as HTMLElement, {
            slide: entry(),
            build: ({ dots }) => dots.map(() => ({ x: 220, y: 300, r: 2, c: "white", a: 1 })),
          }).destroy,
      })
    );
    await player({ index: 2, slide: at_220 });
    await expect.element(page.getByText("Slide readings")).toBeVisible();
    await expect.poll(pushed, { timeout: 4_000 }).toBeLessThan(1);

    const stage = page.getByRole("region").last();
    const left = stage.element().getBoundingClientRect();
    const position = { x: 200 - left.x, y: 300 - left.y };
    const touch = { pointerType: "touch", clientX: 200, clientY: 300, bubbles: true, buttons: 1 };
    stage.element().dispatchEvent(new PointerEvent("pointermove", touch));
    await new Promise((done) => setTimeout(done, 300));
    expect(pushed()).toBeLessThan(1);

    await stage.hover({ position });
    await expect.poll(pushed).toBeGreaterThan(28);
    expect(pushed()).toBeLessThan(32);

    // What a dialog or a menu puts in the story's element is not the story.
    const overlay = document.createElement("div");
    document.querySelector(".wrapped-story")!.append(overlay);
    const over = { pointerType: "mouse", clientX: 200, clientY: 300, bubbles: true };
    overlay.dispatchEvent(new PointerEvent("pointermove", over));
    await expect.poll(pushed, { timeout: 4_000 }).toBeLessThan(1);
    overlay.remove();

    document.querySelector(".sky")!.dispatchEvent(new PointerEvent("pointermove", over));
    await expect.poll(pushed).toBeGreaterThan(28);
    document.querySelector(".wrapped-story")!.dispatchEvent(new PointerEvent("pointerleave", over));
    await expect.poll(pushed, { timeout: 4_000 }).toBeLessThan(1);

    const press = { pointerType: "mouse", clientX: 200, clientY: 300, bubbles: true };
    stage.element().dispatchEvent(new PointerEvent("pointerdown", { ...press, buttons: 1 }));
    await expect.poll(pushed).toBeGreaterThan(85);
    stage.element().dispatchEvent(new PointerEvent("pointercancel", press));

    await stage.click({ position });
    await expect.element(page.getByText("Slide kit")).toBeVisible();
    vi.restoreAllMocks();
  });

  it("announces the position politely", async () => {
    await player({ index: 1 });

    await expect.element(page.getByText("Slide 2 of 5: The year in numbers")).toBeInTheDocument();
  });

  it("closes back to the dashboard", async () => {
    await player();

    await expect.element(page.getByRole("link", { name: "Close" })).toHaveAttribute("href", "/");
  });

  it("does not skip the slide when frames stop while the tab is hidden", async () => {
    const frames: FrameRequestCallback[] = [];
    vi.stubGlobal("requestAnimationFrame", (callback: FrameRequestCallback) =>
      frames.push(callback)
    );
    vi.stubGlobal("cancelAnimationFrame", () => {});
    const frame = (now: number) => frames.splice(0).forEach((callback) => callback(now));
    try {
      await player({ index: 2 });
      await expect.element(page.getByText("Slide readings")).toBeVisible();

      const start = performance.now();
      frame(start + 16);
      // No frames run for ten seconds, then the tab comes back.
      frame(start + 10_016);
      frame(start + 10_032);

      await expect.element(page.getByText("Slide readings")).toBeVisible();
      expect(page.getByText("Slide kit").query()).toBeNull();
    } finally {
      vi.unstubAllGlobals();
    }
  });

  it("waits while focus is on a control in the slide", async () => {
    await player({
      slide: linked_snippet,
      slides: [
        { kind: "cover", chapter: "Cover", seconds: 0.2 },
        { kind: "coda", chapter: "Coda", seconds: 30 },
      ],
    });
    const link = page.getByRole("link", { name: "More about it" });
    await expect.element(link).toBeVisible();
    (link.element() as HTMLElement).focus();

    await new Promise((done) => setTimeout(done, 600));
    await expect.element(page.getByText("Slide cover")).toBeVisible();

    (page.getByRole("main").element() as HTMLElement).focus();
    await expect.element(page.getByText("Slide coda")).toBeVisible();
  });

  it("keeps the formation of the slide it moved to once the slide before it has faded out", async () => {
    await player({ slide: plotted_snippet, paused: true });
    await expect.element(page.getByText("Slide cover")).toBeVisible();

    for (const next of [
      page.getByRole("heading", { name: "The year in numbers" }),
      page.getByText("Slide readings"),
      page.getByText("Slide kit"),
    ]) {
      await userEvent.keyboard("{ArrowRight}");
      await expect.element(next).toBeVisible();
      // The slide before it lets go of its formation when it has faded out and leaves the page.
      await expect.poll(() => document.querySelectorAll("[data-story-slide]")).toHaveLength(1);
      expect(registry.regs).toHaveLength(1);
    }
  });
});

describe("the shade behind the words", () => {
  const LINE = 20;
  /** Each page has one line, further down than the page before, that rises into place. */
  const TOPS: Record<string, number> = { cover: 100, readings: 300, kit: 500, coda: 600 };
  const rising_snippet = createRawSnippet((entry: () => SlideEntry<StorySlide>) => ({
    render: () => `<div>
      <style>@keyframes rise-far { from { transform: translateY(200px) } }</style>
      <p style="position:fixed;top:${TOPS[kindOf(entry())]}px;margin:0;line-height:${LINE}px;
        animation:rise-far 5s both">Slide ${kindOf(entry())}</p></div>`,
  }));

  /** How far down the shade reaches, in pixels. */
  const reach = () =>
    Number(document.querySelector<HTMLElement>(".shade")!.style.getPropertyValue("--words-end")) *
    innerHeight;
  const near = (kind: string) => {
    const end = TOPS[kind]! + LINE;
    expect(reach()).toBeGreaterThan(end - 5);
    expect(reach()).toBeLessThanOrEqual(end + 1);
  };

  it("reaches to where the words come to rest, not to where they rise from", async () => {
    await page.viewport(390, 844);
    await player({ slide: rising_snippet, index: 3, paused: true });

    await vi.waitFor(() => near("kit"));
    await document.fonts.ready;
    near("kit");
    const line = page.getByText("Slide kit").element();
    expect(line.getBoundingClientRect().top).toBeGreaterThan(TOPS.kit! + 20);
  });

  it("is that of the page on screen when the reader goes on and at once back", async () => {
    await page.viewport(390, 844);
    await player({ slide: rising_snippet, index: 2, paused: true });
    await vi.waitFor(() => near("readings"));
    const first = document.querySelector("[data-story-slide]");

    const press = (key: string) => dispatchEvent(new KeyboardEvent("keydown", { key }));
    press("ArrowRight");
    await tick();
    near("kit");
    press("ArrowLeft");
    await vi.waitFor(() => near("readings"));
    // The page that was still fading came back; it was not built again.
    expect(first!.isConnected).toBe(true);
  });
});
