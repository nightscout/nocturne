import type { EngineHost } from "water-ui";

type Engine = Pick<EngineHost, "ready" | "booting" | "warmWhenIdle" | "whenNotBooting">;

export interface HeroPaintOptions {
  engine: Engine;
  reducedMotion: boolean;
  /** Calls back once the element is in view; returns the stop. */
  whenSeen?: (element: Element, seen: () => void) => () => void;
}

/**
 * Calls `due` when a docs hero may mount its artwork, and returns the cancel.
 *
 * A player created on a cold engine draws its baked still, and one that lets go of the engine when
 * it finishes (every `autoplay="once"` player) keeps that still for good, so a hero mounted at
 * hydration would never paint. This waits until the hero is in view, warms the engine at the next
 * idle period and lets it mount once the boot has settled, so the artwork paints live and the boot
 * is paid only on a page whose hero is seen. Where there is no GPU the warm-up settles false and
 * the artwork draws its baked reveal or still.
 *
 * It is due at once when the engine is already up (a client-side navigation) or under reduced
 * motion, where the artwork draws its finished picture and there is no reveal to wait for. A hero
 * in a palette with no baked still then boots the engine for that picture.
 */
export function heroPaintWhenDue(
  element: Element,
  due: () => void,
  options: HeroPaintOptions
): () => void {
  const { engine, reducedMotion, whenSeen = observeSeen } = options;
  if (reducedMotion || (engine.ready && !engine.booting)) {
    due();
    return () => {};
  }
  let current = true;
  let seen = false;
  const onSeen = () => {
    if (seen) return;
    seen = true;
    // A microtask, since the first sighting can be reported before `whenSeen` returns the stop.
    queueMicrotask(() => stop());
    void engine
      .warmWhenIdle()
      .then(() => engine.whenNotBooting())
      .then(() => {
        if (current) due();
      });
  };
  const stop = whenSeen(element, onSeen);
  return () => {
    current = false;
    stop();
  };
}

function observeSeen(element: Element, seen: () => void): () => void {
  const observer = new IntersectionObserver((entries) => {
    if (entries.some((entry) => entry.isIntersecting)) seen();
  });
  observer.observe(element);
  return () => observer.disconnect();
}
