import { cdp, page } from "vitest/browser";

/**
 * Turns the browser's forced colors (Windows high contrast) on, in a light or a dark palette, or
 * off.
 */
export const forceColors = (palette: "light" | "dark" | false) =>
  cdp().send("Emulation.setEmulatedMedia", {
    features: [
      { name: "forced-colors", value: palette ? "active" : "none" },
      { name: "prefers-color-scheme", value: palette || "" },
    ],
  });

/** What the browser paints on the whole screen now. */
export async function painted(): Promise<ImageData> {
  const shot = await page.screenshot({ base64: true, save: false } as never);
  const data = typeof shot === "string" ? shot : (shot as { base64: string }).base64;
  const image = await createImageBitmap(
    await (await fetch(`data:image/png;base64,${data}`)).blob()
  );
  const canvas = new OffscreenCanvas(innerWidth, innerHeight);
  const context = canvas.getContext("2d")!;
  context.drawImage(image, 0, 0, innerWidth, innerHeight);
  return context.getImageData(0, 0, innerWidth, innerHeight);
}

/**
 * How many pixels in `el` and up to `reach` pixels around it stand out in `after` from what
 * `before` has there, as a share of the length of its edge. A line of one pixel around it gives
 * about 1, a caret or an underline less.
 */
export function markAround(el: Element, before: ImageData, after: ImageData, reach = 5): number {
  const box = el.getBoundingClientRect();
  const [left, top] = [Math.floor(box.left) - reach, Math.floor(box.top) - reach];
  const [right, bottom] = [Math.ceil(box.right) + reach, Math.ceil(box.bottom) + reach];
  if (left < 0 || top < 0 || right > before.width || bottom > before.height)
    throw new Error(`Off the screen: ${left}, ${top} to ${right}, ${bottom}`);
  let changed = 0;
  for (let y = top; y < bottom; y++)
    for (let x = left; x < right; x++) {
      const at = (y * before.width + x) * 4;
      const apart = Math.max(
        ...[0, 1, 2].map((k) => Math.abs(before.data[at + k]! - after.data[at + k]!))
      );
      if (apart > 128) changed++;
    }
  return changed / (2 * (box.width + box.height));
}
