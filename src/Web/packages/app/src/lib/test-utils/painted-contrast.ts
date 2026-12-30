// How well words read against what the browser paints behind them, from a screenshot.
import { page } from "vitest/browser";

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
export async function lowestContrast(els: HTMLElement[]): Promise<Record<string, number>> {
  const inks = els.map((el) => rgba(getComputedStyle(el)[el.closest("svg") ? "fill" : "color"]));
  const opacities = els.map((el) => Number(getComputedStyle(el).opacity));
  const hide = document.createElement("style");
  hide.textContent = `* * { color: transparent !important; -webkit-text-fill-color: transparent !important; text-shadow: none !important }`;
  hide.textContent += "svg text { fill: transparent !important }";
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
    // Its own words, not what stands beside them, such as the dot of a legend.
    const rects = [...el.childNodes]
      .filter((node) => node.nodeType === Node.TEXT_NODE && node.textContent!.trim())
      .flatMap((node) => {
        const range = document.createRange();
        range.selectNodeContents(node);
        return [...range.getClientRects()];
      });
    const alpha = inks[i]![3] * opacities[i]!;
    let lowest = Infinity;
    if (rects.length === 0) throw new Error(`Not painted: ${el.textContent}`);
    for (const r of rects) {
      // A line is a little taller than its letters.
      if (r.bottom > innerHeight + 3 || r.right > innerWidth + 1)
        throw new Error(
          `Off the screen: ${el.textContent} (${Math.round(r.right)}, ${Math.round(r.bottom)})`
        );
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
    const text = el.textContent!.trim().slice(0, 30);
    out[text] = Math.min(lowest, out[text] ?? Infinity);
  });
  return out;
}

/** The elements under `slide` that hold words themselves. */
export function wordsOn(slide: Element): HTMLElement[] {
  return [...slide.querySelectorAll<HTMLElement>("*")].filter((el) =>
    [...el.childNodes].some((n) => n.nodeType === Node.TEXT_NODE && n.textContent!.trim())
  );
}
