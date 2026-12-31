import type { ChartJoin } from "./chart-join.svelte.js";
import {
  atTop,
  grownShare,
  movingParts,
  switchedParts,
  type BarPart,
  type FieldShape,
  type PartBoxes,
  type PartMoves,
  type Switched,
  valueInBar,
} from "./glucose-bar-motion.js";

/** Shows the value for the short fade of a part that changes over, so it can be read all the time. */
const CHANGEOVER = [{ opacity: 0.4 }, { opacity: 1 }];
const CHANGEOVER_MS = 220;
/** Free space, in pixels, between the bar and what the browser scrolls to. */
const SCROLL_GAP = 12;

const pixels = (value: number) => `${Math.round(value * 100) / 100}px`;

interface Options {
  /** The box in the page that keeps the place of the field and reaches to the end of the page. */
  lane: HTMLElement;
  /** The box in it that holds the field and sticks. */
  stick: HTMLElement;
  join: () => ChartJoin | undefined;
  /** Whether the screen is too low for the field, which is then the bar from the start. */
  short: () => boolean;
  reducedMotion: () => boolean;
}

/**
 * Makes the field shrink to a bar as the page scrolls, and stay. The field keeps its size in the
 * page: `position: sticky` leaves only its lower edge on the screen, and the parts are moved within
 * it, so nothing below it jumps. The parts are laid out by the stylesheet at both ends, `data-bar`
 * on the field being the bar, and are moved between the two places with transforms.
 *
 * Styles are set through the CSSOM only, which a content security policy allows.
 */
export function followScroll({ lane, stick, join, short, reducedMotion }: Options) {
  const root = document.documentElement;
  const main = lane.closest("main") ?? document.body;
  let shape: FieldShape | null = null;
  let travels = false;
  let switched: Switched | null = null;
  let frame = 0;

  const field = () => stick.querySelector<HTMLElement>('[data-slot="glucose-field"]')!;
  const face = () => stick.querySelector<HTMLElement>("[role=img]")!;
  const parts = () => [...stick.querySelectorAll<HTMLElement>("[data-part]")];

  function boxes(origin: { left: number; top: number }): PartBoxes {
    const found: PartBoxes = {};
    for (const part of parts()) {
      const { left, top, width, height } = part.getBoundingClientRect();
      if (width > 0 && height > 0)
        found[part.dataset.part as BarPart] = {
          x: left - origin.left,
          y: top - origin.top,
          width,
          height,
        };
    }
    return found;
  }

  function rest() {
    for (const { style } of parts()) {
      style.transform = "";
      style.opacity = "";
    }
  }

  function measure() {
    const element = field();
    const wasBar = element.hasAttribute("data-bar");
    const low = short();
    rest();
    face().style.transform = "";
    element.removeAttribute("data-moving");
    element.toggleAttribute("data-bar", low);
    element.toggleAttribute("data-grows", !low);
    stick.style.minHeight = "";
    if (!low) stick.style.minHeight = pixels(face().getBoundingClientRect().height);

    element.setAttribute("data-moving", "");
    const box = element.getBoundingClientRect();
    const full = boxes(box);
    element.removeAttribute("data-moving");

    element.setAttribute("data-bar", "");
    const barFace = face().getBoundingClientRect();
    const bar = boxes({ left: box.left, top: barFace.top });
    element.toggleAttribute("data-bar", wasBar || low);

    const grow = Math.max(0, box.left - barFace.left);
    shape = {
      height: box.height,
      grow,
      barHeight: Math.min(barFace.height, box.height),
      full,
      bar,
    };
    const oneLine = (a?: { y: number; height: number }, b?: { y: number; height: number }) =>
      !a || !b || Math.abs(a.y + a.height / 2 - b.y - b.height / 2) < 4;
    const wraps =
      full.word &&
      full.word.height >
        1.5 * parseFloat(getComputedStyle(element.querySelector('[data-part="word"]')!).fontSize);
    // The word goes down to the line of the age on the way, and needs the room beside it there.
    const besideAge =
      !full.word ||
      !full.age ||
      full.word.width + full.age.width + 10 <= box.width - 2 * full.word.x;
    travels =
      !wraps &&
      besideAge &&
      oneLine(bar.value, bar.age) &&
      oneLine(bar.value, bar.word) &&
      oneLine(full.detail, full.age);
    stick.style.top = `calc(var(--app-chrome-top, 0px) + ${pixels(shape.barHeight - shape.height)})`;
    root.style.setProperty("--glucose-bar-height", pixels(shape.barHeight));
  }

  function draw(moves: PartMoves) {
    for (const { dataset, style } of parts()) {
      const move = moves[dataset.part as BarPart];
      style.transform = move
        ? `translate(${pixels(move.x)}, ${pixels(move.y)}) scale(${move.scale})`
        : "";
      style.opacity = move && move.opacity < 1 ? String(move.opacity) : "";
    }
  }

  function fade(names: readonly BarPart[]) {
    for (const part of parts())
      if (names.includes(part.dataset.part as BarPart)) part.animate(CHANGEOVER, CHANGEOVER_MS);
  }

  function update() {
    cancelAnimationFrame(frame);
    frame = 0;
    if (!shape) measure();
    const { height, barHeight, grow } = shape!;
    const element = field();
    const range = height - barHeight;
    const laneTop = lane.getBoundingClientRect().top;
    const below = Math.max(0, Math.floor(main.getBoundingClientRect().bottom - laneTop - height));
    const top = parseFloat(getComputedStyle(stick).top) + range;
    const past = top - laneTop;
    const hidden = Math.max(0, Math.min(range, past));
    const done = past >= range - 0.5;
    const still = !travels || reducedMotion();
    const now = switchedParts(shape!, hidden);
    const bar = done || short() || (still && now.word);

    element.toggleAttribute("data-bar", bar);
    element.toggleAttribute("data-moving", !bar && hidden > 0);
    stick.toggleAttribute("data-stuck", done && past > 0);

    if (bar || hidden === 0) rest();
    else if (!still) draw(movingParts(shape!, hidden));
    else draw(now.value ? valueInBar(shape!, hidden) : { leading: atTop(hidden) });
    // The bar is laid out on the lower edge of the field, and this one is not there yet.
    const up = bar && !short() && hidden < range ? `translateY(${pixels(hidden - range)})` : "";
    face().style.transform = up;
    const control = stick.querySelector<HTMLElement>('[data-part="leading"]');
    if (control && bar) control.style.transform = up;
    if (still && switched && !short()) {
      if (switched.value !== now.value) fade(["value", "unit", "arrow"]);
      if (switched.word !== now.word) fade(["word", "age"]);
    }
    switched = now;

    const wide = done ? 1 : still ? Number(now.word) : grownShare(shape!, hidden);
    element.style.setProperty("--grow", pixels(grow * wide));

    const joined = join();
    if (joined) {
      joined.covered = Math.max(0, top + barHeight - (laneTop + height));
      joined.grow = grow * wide;
    }
    lane.style.setProperty("--below", pixels(below));
    root.style.scrollPaddingTop = pixels(top + barHeight + SCROLL_GAP);
  }

  const next = () => {
    frame ||= requestAnimationFrame(update);
  };
  const again = () => {
    shape = null;
    update();
  };

  const sizes = new ResizeObserver(again);
  sizes.observe(main);
  sizes.observe(stick);
  const words = new MutationObserver(again);
  words.observe(stick, { subtree: true, childList: true, characterData: true });
  window.addEventListener("scroll", next, { passive: true });
  window.addEventListener("resize", again);
  void document.fonts.ready.then(() => stick.isConnected && again());

  return {
    again,
    stop() {
      cancelAnimationFrame(frame);
      sizes.disconnect();
      words.disconnect();
      window.removeEventListener("scroll", next);
      window.removeEventListener("resize", again);
      root.style.removeProperty("--glucose-bar-height");
      root.style.removeProperty("scroll-padding-top");
    },
  };
}
