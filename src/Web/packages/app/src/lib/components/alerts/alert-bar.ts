/** Less than this, in pixels, is not worth closing the bar for. */
const LEAST_GAIN = 24;
/** A bar that takes more of the screen than this closes on a wide window too. */
const LARGEST_SHARE = 0.25;
/** The most of the screen that an open bar covers while the keyboard is in it. */
const HELD_SHARE = 0.5;
/** How long the buttons of an alert that came or moved take no press of a pointer. */
const SETTLE_MS = 500;
/** A button that moved less than this, in pixels, is still under the finger that aims at it. */
const SAME_PLACE = 24;
/** Free space, in pixels, between the bar and what the browser scrolls to. */
const SCROLL_GAP = 12;
/** As the header slides, which is above the bar on a phone. */
const SLIDE = { duration: 300, easing: "cubic-bezier(0.4, 0, 0.2, 1)" };

const pixels = (value: number) => `${Math.round(value * 100) / 100}px`;

interface Options {
  /** Stands in the page directly before the bar, with `top` at the place where the bar stops. */
  start: HTMLElement;
  bar: HTMLElement;
  phone: () => boolean;
  /** Whether the bar goes with a header that slides. */
  slides: () => boolean;
}

/** Where the answer of an alert is, from the top of the screen and from the lower edge of the bar. */
interface Place {
  screen: number;
  bar: number;
}

/**
 * Keeps the alert bar on the screen as the page scrolls, and closes it to one row where the whole
 * of it takes too much room. The bar keeps its size in the page: `position: sticky` leaves only its
 * lower edge on the screen, so nothing below it jumps. `data-closed` on the bar is the closed form,
 * which the stylesheet lays out from the same elements.
 *
 * A press must not reach another alert than the one it was meant for, nor one that nobody has seen.
 * The buttons stay the elements of their alert, so a press that began on one never ends on another.
 * The buttons of an alert that came, or that moved with no scroll, take no press for a moment.
 */
export function followAlertBar({ start, bar, phone, slides }: Options) {
  const root = document.documentElement;
  let frame = 0;
  let sizes: { open: number; closed: number } | null = null;
  let measured = "";
  let lastStop: number | undefined;
  let lastScroll: number | undefined;
  let places = new Map<string, Place>();
  const settling = new Map<string, ReturnType<typeof setTimeout>>();

  const width = () => `${bar.offsetWidth} ${getComputedStyle(root).fontSize}`;

  function placesNow(): Map<string, Place> {
    // Where a slide ends, not where it is.
    const slide = parseFloat(getComputedStyle(bar).translate.split(" ")[1] ?? "0") || 0;
    const edge = bar.getBoundingClientRect().bottom;
    const found = new Map<string, Place>();
    for (const row of bar.querySelectorAll<HTMLElement>("[data-alert]")) {
      const { top, height } = row.querySelector("[data-answer]")!.getBoundingClientRect();
      if (height > 0) found.set(row.dataset.alert!, { screen: top - slide, bar: edge - top });
    }
    return found;
  }

  function measure() {
    const closed = bar.hasAttribute("data-closed");
    const { scrollTop } = bar;
    // The page does not get shorter meanwhile, which would move one that is scrolled to its end.
    bar.style.marginBottom = pixels(root.clientHeight + bar.offsetHeight);
    bar.style.minHeight = bar.style.maxHeight = "";
    bar.removeAttribute("data-closed");
    const open = bar.getBoundingClientRect().height;
    bar.setAttribute("data-closed", "");
    sizes = { open, closed: bar.getBoundingClientRect().height };
    bar.toggleAttribute("data-closed", closed);
    measured = width();
    return scrollTop;
  }

  function settle(id: string) {
    clearTimeout(settling.get(id));
    const buttons = bar.querySelectorAll(`[data-alert="${CSS.escape(id)}"] button`);
    for (const button of buttons) button.setAttribute("aria-disabled", "true");
    settling.set(
      id,
      setTimeout(() => {
        settling.delete(id);
        for (const button of buttons) button.removeAttribute("aria-disabled");
      }, SETTLE_MS)
    );
  }

  /** `rows` is whether the rows can be others than before, not only elsewhere by a scroll. */
  function update(rows: boolean) {
    cancelAnimationFrame(frame);
    frame = 0;
    const scrolled = sizes ? bar.scrollTop : measure();
    const { open, closed } = sizes!;
    const gain = open - closed;
    const closes =
      gain >= LEAST_GAIN && (phone() || open > window.innerHeight * LARGEST_SHARE) ? gain : 0;
    const stop = parseFloat(getComputedStyle(start).top) || 0;
    const from = start.getBoundingClientRect().top;
    const stuck = from < stop - 0.5;
    // Closing would take the control away that the keyboard is on. A bar that it has opened stays open
    // for a press of the mouse too.
    const focused = bar.querySelector<HTMLElement>(
      bar.hasAttribute("data-held") ? ":focus" : ":focus-visible"
    );
    const held = closes > 0 && stuck && focused !== null;
    const close = closes > 0 && !held && from <= stop - closes + 0.5;
    const heldHeight = Math.min(open, window.innerHeight * HELD_SHARE);
    const height = held ? heldHeight : open - closes;

    const changed = rows || close !== bar.hasAttribute("data-closed");
    bar.toggleAttribute("data-closed", close);
    bar.toggleAttribute("data-held", held);
    bar.toggleAttribute("data-stuck", stuck);
    bar.style.minHeight = close ? pixels(open) : "";
    bar.style.maxHeight = held ? pixels(heldHeight) : "";
    bar.style.marginBottom = held ? pixels(open - heldHeight) : "";
    bar.style.top = `calc(var(--app-alert-top, 0px) - ${pixels(held ? 0 : closes)})`;
    root.style.setProperty("--alert-bar-height", pixels(height));

    if (held) {
      bar.scrollTop = scrolled;
      const box = bar.getBoundingClientRect();
      const control = focused.getBoundingClientRect();
      if (control.top < box.top + SCROLL_GAP) bar.scrollTop -= box.top + SCROLL_GAP - control.top;
      else if (control.bottom > box.bottom - SCROLL_GAP)
        bar.scrollTop += control.bottom - box.bottom + SCROLL_GAP;
    }
    if (lastStop !== undefined && lastStop !== stop && stuck && slides())
      bar.animate([{ translate: `0 ${lastStop - stop}px` }, { translate: "0 0" }], SLIDE);
    lastStop = stop;

    // On the pages that hold the bar in a fixed box it is whole wherever they are scrolled to.
    const { scrollY } = window;
    const whole = scrollY > 0 && !stuck ? bar.getBoundingClientRect().bottom : 0;
    const lower = Math.max(stop + height, Math.min(whole, window.innerHeight * HELD_SHARE));
    root.style.setProperty("--alert-scroll-padding", pixels(lower + SCROLL_GAP));

    const now = placesNow();
    const unscrolled = scrollY === lastScroll;
    lastScroll = scrollY;
    if (changed || unscrolled)
      for (const [id, place] of now) {
        const before = places.get(id);
        const onScreen = before ? Math.abs(place.screen - before.screen) : Infinity;
        // A scroll that closes the bar moves it on the screen too, which is no change of its rows.
        const moved =
          rows || unscrolled || !before
            ? onScreen
            : Math.min(onScreen, Math.abs(place.bar - before.bar));
        if (moved > SAME_PLACE) settle(id);
      }
    places = now;
  }

  const again = () => {
    sizes = null;
    update(true);
  };
  const next = () => {
    frame ||= requestAnimationFrame(() => update(false));
  };

  const settles = ({ target }: Event) => {
    if (!(target instanceof Element)) return false;
    const id = target.closest<HTMLElement>("[data-alert]")?.dataset.alert;
    return id !== undefined && settling.has(id);
  };
  /** Whether the press that is on its way began too early. It can end long after. */
  let early: boolean | undefined;
  let ended: ReturnType<typeof setTimeout> | undefined;
  let pointer: number | undefined;
  const begin = (event: PointerEvent) => {
    clearTimeout(ended);
    pointer = event.pointerId;
    early = settles(event);
  };
  // A press can end with no click. The click of a tap comes a little after its end.
  const end = ({ pointerId }: PointerEvent) => {
    if (pointerId !== pointer) return;
    clearTimeout(ended);
    ended = setTimeout(() => (early = undefined), SETTLE_MS);
  };
  const guard = (event: MouseEvent) => {
    // The keyboard is on its button already, and a click with no pointer before it is judged now.
    const refused = event.detail > 0 && (early ?? settles(event));
    early = undefined;
    if (!refused) return;
    event.preventDefault();
    event.stopPropagation();
  };

  const observer = new ResizeObserver(() => {
    if (measured === width()) update(false);
    else again();
  });
  observer.observe(bar);
  if (bar.parentElement) observer.observe(bar.parentElement);
  const words = new MutationObserver(again);
  words.observe(bar, { subtree: true, childList: true, characterData: true });
  // A scroll in the bar itself moves the rows, which is no change of them.
  bar.addEventListener("scroll", () => (places = placesNow()), { passive: true });
  // The size of a button is animated when the text size changes.
  bar.addEventListener("transitionend", ({ propertyName }) => propertyName === "height" && again());
  bar.addEventListener("pointerdown", begin, true);
  bar.addEventListener("click", guard, true);
  // On its way from one control to the next the focus is nowhere, so the bar waits a frame.
  bar.addEventListener("focusin", next);
  bar.addEventListener("focusout", next);
  window.addEventListener("pointerup", end);
  window.addEventListener("pointercancel", end);
  window.addEventListener("scroll", next, { passive: true });
  window.addEventListener("resize", again);
  void document.fonts.ready.then(() => bar.isConnected && again());

  return {
    again,
    stop() {
      cancelAnimationFrame(frame);
      for (const timer of settling.values()) clearTimeout(timer);
      observer.disconnect();
      words.disconnect();
      clearTimeout(ended);
      window.removeEventListener("pointerup", end);
      window.removeEventListener("pointercancel", end);
      window.removeEventListener("scroll", next);
      window.removeEventListener("resize", again);
      root.style.removeProperty("--alert-bar-height");
      root.style.removeProperty("--alert-scroll-padding");
    },
  };
}
