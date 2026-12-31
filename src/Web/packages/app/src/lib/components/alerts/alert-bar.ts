/** Less than this, in pixels, is not worth closing the bar for. */
const LEAST_GAIN = 24;
/** A bar that takes more of the screen than this closes on a wide window too. */
const LARGEST_SHARE = 0.25;
/** The most of the screen that an open bar covers while the keyboard is in it. */
const HELD_SHARE = 0.5;
/** How long a button that came to where another alert had its button takes no press. */
const SETTLE_MS = 500;
/** Free space, in pixels, between the bar and what the browser scrolls to. */
const SCROLL_GAP = 12;

const pixels = (value: number) => `${Math.round(value * 100) / 100}px`;

interface Options {
  /** Stands in the page directly before the bar, with `top` at the place where the bar stops. */
  start: HTMLElement;
  bar: HTMLElement;
  phone: () => boolean;
}

/**
 * Keeps the alert bar on the screen as the page scrolls, and closes it to one row where the whole
 * of it takes too much room. The bar keeps its size in the page: `position: sticky` leaves only its
 * lower edge on the screen, so nothing below it jumps. `data-closed` on the bar is the closed form,
 * which the stylesheet lays out from the same elements.
 *
 * A press must not reach another alert than the one it was meant for. The buttons stay the elements
 * of their alert, so a press that began on one never ends on another. A button that comes to where
 * another alert had its button takes no press for a moment.
 */
export function followAlertBar({ start, bar, phone }: Options) {
  const root = document.documentElement;
  let frame = 0;
  let sizes: { open: number; closed: number } | null = null;
  let measured = "";
  let places = new Map<string, DOMRect>();
  const settling = new Map<string, number>();

  const rows = () => [...bar.querySelectorAll<HTMLElement>("[data-alert]")];
  const placesNow = () =>
    new Map(
      rows()
        .map((row) => [row.dataset.alert!, row.querySelector("[data-answer]")] as const)
        .map(([id, button]) => [id, button!.getBoundingClientRect()] as const)
        .filter(([, { height }]) => height > 0)
    );

  function measure() {
    const closed = bar.hasAttribute("data-closed");
    bar.style.minHeight = bar.style.maxHeight = "";
    bar.removeAttribute("data-closed");
    const open = bar.getBoundingClientRect().height;
    bar.setAttribute("data-closed", "");
    sizes = { open, closed: bar.getBoundingClientRect().height };
    bar.toggleAttribute("data-closed", closed);
    measured = `${bar.offsetWidth} ${getComputedStyle(root).fontSize}`;
  }

  /** `changed` is whether the rows can be others than before, not only elsewhere by a scroll. */
  function update(changed: boolean) {
    cancelAnimationFrame(frame);
    frame = 0;
    if (!sizes) measure();
    const { open, closed } = sizes!;
    const gain = open - closed;
    const closes =
      gain >= LEAST_GAIN && (phone() || open > window.innerHeight * LARGEST_SHARE) ? gain : 0;
    // Closing would take the control away that the keyboard is on.
    const held = closes > 0 && bar.querySelector(":focus-visible") !== null;
    const stop = parseFloat(getComputedStyle(start).top) || 0;
    const close = closes > 0 && !held && start.getBoundingClientRect().top <= stop - closes + 0.5;
    const heldHeight = Math.min(open, window.innerHeight * HELD_SHARE);
    const height = held ? heldHeight : open - closes;

    if (close !== bar.hasAttribute("data-closed")) changed = true;
    bar.toggleAttribute("data-closed", close);
    bar.toggleAttribute("data-held", held);
    bar.style.minHeight = close ? pixels(open) : "";
    bar.style.maxHeight = held ? pixels(heldHeight) : "";
    bar.style.marginBottom = held ? pixels(open - heldHeight) : "";
    bar.style.top = `calc(var(--app-alert-top, 0px) - ${pixels(held ? 0 : closes)})`;
    root.style.setProperty("--alert-bar-height", pixels(height));
    root.style.setProperty("--alert-scroll-padding", pixels(stop + height + SCROLL_GAP));

    const now = placesNow();
    if (changed)
      for (const [id, place] of now)
        for (const [other, before] of places)
          if (other !== id && place.top < before.bottom && place.bottom > before.top)
            settling.set(id, performance.now());
    places = now;
  }

  const again = () => {
    sizes = null;
    update(true);
  };
  const next = () => {
    frame ||= requestAnimationFrame(() => update(false));
  };
  // A press from the keyboard or a screen reader names its button, so only a pointer can miss.
  const guard = (event: MouseEvent) => {
    const id = (event.target as Element).closest<HTMLElement>("[data-alert]")?.dataset.alert;
    const since = id === undefined ? undefined : settling.get(id);
    if (event.detail === 0 || since === undefined || performance.now() - since > SETTLE_MS) return;
    event.preventDefault();
    event.stopPropagation();
  };
  const focusMoved = () => queueMicrotask(() => bar.isConnected && update(false));

  const observer = new ResizeObserver(() => {
    if (measured === `${bar.offsetWidth} ${getComputedStyle(root).fontSize}`) update(false);
    else again();
  });
  observer.observe(bar);
  if (bar.parentElement) observer.observe(bar.parentElement);
  const words = new MutationObserver(again);
  words.observe(bar, { subtree: true, childList: true, characterData: true });
  bar.addEventListener("click", guard, true);
  bar.addEventListener("focusin", focusMoved);
  bar.addEventListener("focusout", focusMoved);
  window.addEventListener("scroll", next, { passive: true });
  window.addEventListener("resize", again);
  void document.fonts.ready.then(() => bar.isConnected && again());

  return {
    again,
    stop() {
      cancelAnimationFrame(frame);
      observer.disconnect();
      words.disconnect();
      window.removeEventListener("scroll", next);
      window.removeEventListener("resize", again);
      root.style.removeProperty("--alert-bar-height");
      root.style.removeProperty("--alert-scroll-padding");
    },
  };
}
