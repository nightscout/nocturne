import type { Build, Target } from "./dot-field.svelte.js";
import type { Paint } from "./paints.js";

export interface DigitsOptions {
  /** Montserrat weight, 100 to 900. */
  weight?: number;
  c?: Paint;
}

/**
 * Text drawn in dots: the cover's year and the chapter hours. The text is set in the brand face on
 * a scratch canvas filling the box, and every dot that lands on a lit cell of a grid over it takes
 * that place; the rest go back to the sky.
 */
export const digits =
  (text: string, opts: DigitsOptions = {}): Build =>
  ({ w, h, dots }) => {
    const weight = opts.weight ?? 300;
    const canvas = document.createElement("canvas");
    canvas.width = Math.max(1, Math.ceil(w));
    canvas.height = Math.max(1, Math.ceil(h));
    const ctx = canvas.getContext("2d", { willReadFrequently: true });
    const out: (Target | null)[] = dots.map(() => null);
    if (!ctx) return out;

    let size = h * 0.95;
    // @wc-ignore
    // A CSS font shorthand, not copy.
    ctx.font = `${weight} ${size}px Montserrat, sans-serif`;
    const width = ctx.measureText(text).width;
    if (width > w) size *= w / width;
    // @wc-ignore
    ctx.font = `${weight} ${size}px Montserrat, sans-serif`;
    ctx.textBaseline = "middle";
    ctx.fillStyle = "#fff";
    ctx.fillText(text, 0, h / 2);

    const data = ctx.getImageData(0, 0, canvas.width, canvas.height).data;
    const step = Math.max(2.6, size / 30);
    const points: [number, number][] = [];
    for (let y = 0; y < canvas.height; y += step) {
      for (let x = 0; x < canvas.width; x += step) {
        if (data[(Math.floor(y) * canvas.width + Math.floor(x)) * 4 + 3]! > 140)
          points.push([x, y]);
      }
    }

    // Spread the lit cells over the whole set of dots, so the text takes readings from every
    // part of the year rather than its first weeks.
    const stride = Math.max(1, Math.floor(dots.length / Math.max(1, points.length)));
    points.slice(0, dots.length).forEach(([x, y], k) => {
      out[(k * stride) % dots.length] = {
        x,
        y,
        r: Math.max(1.1, step * 0.36),
        c: opts.c ?? "white",
        a: 0.95,
        o: x / w,
      };
    });
    return out;
  };
