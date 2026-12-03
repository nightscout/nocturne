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

/** Counts a figure up from zero with an exponential ease-out; reduced motion shows it at once. */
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
    node.textContent = show(0);
    const start = performance.now() + delay;
    const tick = (now: number) => {
      const t = Math.min(1, Math.max(0, (now - start) / ms));
      node.textContent = show(t === 1 ? to : to * (1 - Math.pow(2, -10 * t)));
      if (t < 1) frame = requestAnimationFrame(tick);
    };
    frame = requestAnimationFrame(tick);
  };

  run(options);
  return {
    update: run,
    destroy: () => cancelAnimationFrame(frame),
  };
}
