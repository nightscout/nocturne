import { formatLocale } from "#lib/utils/formatting.js";

export interface CountUpOptions {
  to: number;
  ms?: number;
  delay?: number;
  /** Fraction digits shown while counting and at the end. */
  digits?: number;
  /** Formats the figure; the app's number format by default. */
  format?: (value: number) => string;
}

/**
 * Counts a figure up from zero with an exponential ease-out; reduced motion shows it at once.
 *
 * The figure keeps the room of its last value from the start, so nothing around it moves. Not every
 * font has digits of one width, so a value on the way that is wider than the last is drawn
 * narrower. The values on the way are drawn in a shadow root: the page's own text, which a share
 * card and a screen reader read, is the last value throughout.
 */
export function countUp(node: HTMLElement, options: CountUpOptions) {
  let frame = 0;

  const run = ({ to, ms = 1600, delay = 0, digits = 0, format }: CountUpOptions) => {
    cancelAnimationFrame(frame);
    const formatter = new Intl.NumberFormat(formatLocale(), {
      minimumFractionDigits: digits,
      maximumFractionDigits: digits,
    });
    const show = format ?? ((value: number) => formatter.format(value));
    if (matchMedia("(prefers-reduced-motion: reduce)").matches) {
      node.textContent = show(to);
      return;
    }

    const room = document.createElement("span");
    room.textContent = show(to);
    const last = document.createElement("span");
    last.style.opacity = "0";
    last.append(document.createElement("slot"));
    const counting = document.createElement("span");
    counting.ariaHidden = "true";
    counting.style.cssText = "position:absolute;left:0;top:0;transform-origin:left";
    room.style.cssText = "display:inline-block;position:relative;white-space:nowrap";
    room.attachShadow({ mode: "open" }).append(last, counting);
    node.replaceChildren(room);

    const draw = (value: number) => {
      counting.textContent = show(value);
      const width = counting.offsetWidth;
      const fit = width > 0 ? Math.min(1, last.offsetWidth / width) : 1;
      counting.style.transform = fit < 1 ? `scaleX(${fit})` : "";
    };

    draw(0);
    const start = performance.now() + delay;
    const tick = (now: number) => {
      const t = Math.min(1, Math.max(0, (now - start) / ms));
      if (t === 1) {
        node.textContent = show(to);
        return;
      }
      draw(to * (1 - Math.pow(2, -10 * t)));
      frame = requestAnimationFrame(tick);
    };
    frame = requestAnimationFrame(tick);
  };

  run(options);
  return {
    update: run,
    destroy: () => cancelAnimationFrame(frame),
  };
}
