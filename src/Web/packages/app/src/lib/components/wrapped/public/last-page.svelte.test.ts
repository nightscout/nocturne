import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { beforeEach, describe, expect, it } from "vitest";
import {
  WrappedArchetype,
  WrappedSlideKind,
  WrappedUnit,
  type WrappedStory,
} from "@nocturne/api-client";
import PublicStory from "./PublicStory.svelte";

const story: WrappedStory = {
  year: 2026,
  unit: WrappedUnit.Mgdl,
  hour12: true,
  rangeLowMgdl: 70,
  rangeHighMgdl: 180,
  days: [{ day: 0, date: "2026-01-01", tirPercent: 50, full: true, coverage: 1 }],
  dots: [],
  slides: [
    {
      kind: WrappedSlideKind.Coda,
      chapter: "Coda",
      seconds: 60,
      coda: {
        archetype: WrappedArchetype.WeekendRider,
        readings: 98_765,
        tirPercent: 78,
        headlines: [],
      },
    },
  ] as WrappedStory["slides"],
};

type Rgba = [number, number, number, number];

const scratch = () => {
  const canvas = document.createElement("canvas");
  canvas.width = canvas.height = 1;
  return canvas.getContext("2d", { willReadFrequently: true })!;
};

/** A CSS colour as sRGB, 0 to 255, with its alpha 0 to 1. */
function rgba(css: string): Rgba {
  const g = scratch();
  g.fillStyle = css;
  g.fillRect(0, 0, 1, 1);
  const [r, gr, b, a] = g.getImageData(0, 0, 1, 1).data;
  return [r!, gr!, b!, a! / 255];
}

const luminance = ([r, g, b]: readonly number[]) => {
  const [x, y, z] = [r!, g!, b!].map((v) => {
    const c = v / 255;
    return c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4;
  });
  return 0.2126 * x! + 0.7152 * y! + 0.0722 * z!;
};

/** The lowest contrast of `el`'s text against every pixel of what is painted behind it. */
async function lowestContrast(els: HTMLElement[]): Promise<Record<string, number>> {
  const inks = els.map((el) => rgba(getComputedStyle(el).color));
  const opacities = els.map((el) => Number(getComputedStyle(el).opacity));
  const hide = document.createElement("style");
  hide.textContent = `.wrapped-story * { color: transparent !important; text-shadow: none !important }`;
  document.head.append(hide);
  const shot = await page.screenshot({ base64: true, save: false } as never);
  hide.remove();
  const data = typeof shot === "string" ? shot : (shot as { base64: string }).base64;
  const image = await createImageBitmap(
    await (await fetch(`data:image/png;base64,${data}`)).blob()
  );
  const canvas = document.createElement("canvas");
  canvas.width = image.width;
  canvas.height = image.height;
  const g = canvas.getContext("2d", { willReadFrequently: true })!;
  g.drawImage(image, 0, 0);
  const scale = image.width / innerWidth;
  const out: Record<string, number> = {};
  els.forEach((el, i) => {
    const range = document.createRange();
    range.selectNodeContents(el);
    const alpha = inks[i]![3] * opacities[i]!;
    let lowest = Infinity;
    for (const r of range.getClientRects()) {
      const pixels = g.getImageData(
        Math.round(r.x * scale),
        Math.round(r.y * scale),
        Math.max(1, Math.round(r.width * scale)),
        Math.max(1, Math.round(r.height * scale))
      ).data;
      for (let p = 0; p < pixels.length; p += 4) {
        const under = [pixels[p]!, pixels[p + 1]!, pixels[p + 2]!];
        const ink = under.map((c, k) => inks[i]![k]! * alpha + c * (1 - alpha));
        const [light, dark] = [luminance(ink), luminance(under)].sort((a, b) => b - a);
        lowest = Math.min(lowest, (light! + 0.05) / (dark! + 0.05));
      }
    }
    out[el.textContent!.trim().slice(0, 30)] = lowest;
  });
  return out;
}

/** The elements of the slide on screen that hold words themselves. */
function wordsOn(slide: Element): HTMLElement[] {
  return [...slide.querySelectorAll<HTMLElement>("*")].filter((el) =>
    [...el.childNodes].some((n) => n.nodeType === Node.TEXT_NODE && n.textContent!.trim())
  );
}

const slideNow = () => document.querySelector("[data-story-slide]")!;

describe.each([
  [1280, 800],
  [390, 844],
  [360, 640],
  [1920, 1080],
])("the last pages on a %i by %i screen", (width, height) => {
  beforeEach(async () => {
    await page.viewport(width, height);
    const still = document.createElement("style");
    still.dataset.still = "";
    still.textContent = "* { animation: none !important; transition: none !important }";
    document.head.append(still);
    return () => still.remove();
  });

  it("keep every word at WCAG AA against the sunrise", async () => {
    await render(PublicStory, {
      story,
      referralLink: "https://example.com/",
      title: "Shared year in review",
    });
    await expect.element(page.getByText("You are")).toBeVisible();
    await expect.poll(() => document.querySelector(".horizon.shown")).not.toBeNull();
    const low: Record<string, number> = {};
    const measure = async () => {
      for (const [text, ratio] of Object.entries(await lowestContrast(wordsOn(slideNow()))))
        if (ratio < 4.5) low[text] = ratio;
    };
    await measure();

    await userEvent.keyboard("{ArrowRight}");
    await expect.element(page.getByRole("link", { name: "Get Nocturne" })).toBeVisible();
    await expect.poll(() => document.querySelectorAll("[data-story-slide]")).toHaveLength(1);
    await measure();

    expect(low).toEqual({});
  });

  it("draw the button's words with no shadow", async () => {
    await render(PublicStory, { story, referralLink: "https://example.com/", title: "Shared" });
    await userEvent.keyboard("{ArrowRight}");
    const link = page.getByRole("link", { name: "Get Nocturne" });
    await expect.element(link).toBeVisible();
    expect(getComputedStyle(link.element()).textShadow).toBe("none");
  });
});
