import { flushSync, tick } from "svelte";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  TAKEOVER_DEADLINE_MS,
  TAKEOVER_SESSION_KEY,
  TakeoverQueue,
  type TakeoverId,
  type TakeoverSlot,
} from "./takeover-queue.svelte";

interface Surface {
  wants: boolean | undefined;
}

let cleanups: (() => void)[] = [];

function start(options: { onboarding?: boolean } = {}) {
  const shell = $state({ onboarding: options.onboarding ?? true });
  const surfaces = $state<Record<TakeoverId, Surface>>({
    coach: { wants: undefined },
    wrapped: { wants: undefined },
  });
  const slots = {} as Record<TakeoverId, TakeoverSlot>;
  const dismissed: TakeoverId[] = [];
  let queue!: TakeoverQueue;

  cleanups.push(
    $effect.root(() => {
      queue = new TakeoverQueue({ onboardingComplete: () => shell.onboarding });
      for (const id of ["coach", "wrapped"] as const) {
        slots[id] = queue.request({
          id,
          wants: () => surfaces[id].wants,
          offer: () => ({
            title: `${id} title`,
            description: `${id} text`,
            open: () => {},
            dismiss: () => dismissed.push(id),
          }),
        });
      }
    })
  );
  flushSync();

  const set = (id: TakeoverId, wants: boolean | undefined) => {
    surfaces[id].wants = wants;
    flushSync();
  };
  const granted = () => (["coach", "wrapped"] as const).filter((id) => slots[id].granted);
  return { shell, queue, slots, set, granted };
}

beforeEach(() => {
  sessionStorage.clear();
  vi.useFakeTimers();
});

afterEach(() => {
  for (const cleanup of cleanups) cleanup();
  cleanups = [];
  vi.useRealTimers();
  document.body.replaceChildren();
});

describe("the takeover queue", () => {
  it("holds a lower surface back until every higher one has answered", () => {
    const { set, granted } = start();

    set("wrapped", true);
    expect(granted()).toEqual([]);

    set("coach", false);
    expect(granted()).toEqual(["wrapped"]);
  });

  it("gives the floor to the tour first, and defers the announcement to the tray once the tour has used the session", () => {
    const { queue, slots, set, granted } = start();

    set("wrapped", true);
    set("coach", true);
    expect(granted()).toEqual(["coach"]);
    expect(slots.wrapped.deferred).toBe(true);
    expect(sessionStorage.getItem(TAKEOVER_SESSION_KEY)).toBe("coach");

    set("coach", false);

    expect(granted()).toEqual([]);
    expect(queue.waiting.map((offer) => offer.title)).toEqual(["wrapped title"]);
  });

  it("never takes the floor from an open surface for a higher one", () => {
    const { set, granted } = start();
    set("coach", false);
    set("wrapped", true);
    expect(granted()).toEqual(["wrapped"]);

    set("coach", true);
    expect(granted()).toEqual(["wrapped"]);

    set("wrapped", false);
    expect(granted()).toEqual(["coach"]);
  });

  it(`stops waiting for a surface that has not answered after ${TAKEOVER_DEADLINE_MS} ms`, () => {
    const { set, granted } = start();
    set("wrapped", true);

    vi.advanceTimersByTime(TAKEOVER_DEADLINE_MS - 1);
    flushSync();
    expect(granted()).toEqual([]);

    vi.advanceTimersByTime(1);
    flushSync();
    expect(granted()).toEqual(["wrapped"]);
  });

  it("opens nothing new while held, and pauses the tour while it is held", () => {
    const { queue, set, granted } = start();
    const release = queue.hold("import-notice");
    set("coach", true);
    expect(granted()).toEqual([]);

    release();
    flushSync();
    expect(granted()).toEqual(["coach"]);

    const releaseAlert = queue.hold("critical-alert");
    flushSync();
    expect(granted()).toEqual([]);

    releaseAlert();
    flushSync();
    expect(granted()).toEqual(["coach"]);
  });

  it("leaves an open announcement open under a hold", () => {
    const { queue, set, granted } = start();
    set("coach", false);
    set("wrapped", true);

    queue.hold("critical-alert");
    flushSync();

    expect(granted()).toEqual(["wrapped"]);
  });

  it("opens nothing before the onboarding core is done", () => {
    const { shell, set, granted } = start({ onboarding: false });
    set("coach", true);
    expect(granted()).toEqual([]);

    shell.onboarding = true;
    flushSync();
    expect(granted()).toEqual(["coach"]);
  });

  it("lets the announcement open by itself once per session, and still shows a later page's tour", () => {
    const first = start();
    first.set("coach", false);
    first.set("wrapped", true);
    expect(first.granted()).toEqual(["wrapped"]);
    expect(sessionStorage.getItem(TAKEOVER_SESSION_KEY)).toBe("wrapped");

    first.set("wrapped", false);
    first.set("coach", true);
    expect(first.granted()).toEqual(["coach"]);
  });

  it("defers the announcement on a page load after the tour used the session", () => {
    sessionStorage.setItem(TAKEOVER_SESSION_KEY, "coach");
    const { slots, set, granted } = start();

    set("coach", false);
    set("wrapped", true);

    expect(granted()).toEqual([]);
    expect(slots.wrapped.deferred).toBe(true);
  });

  it("offers a deferred surface in the tray until it is dismissed there", () => {
    sessionStorage.setItem(TAKEOVER_SESSION_KEY, "coach");
    const { queue, set } = start();
    set("coach", false);
    set("wrapped", true);

    const [offer] = queue.waiting;
    offer.dismiss();
    set("wrapped", false);

    expect(queue.waiting).toEqual([]);
  });

  it("gives focus back once the surface closes and focus has fallen to the page", async () => {
    const before = document.createElement("button");
    const tip = document.createElement("div");
    tip.tabIndex = -1;
    document.body.append(before, tip);
    before.focus();
    const { set } = start();

    set("coach", true);
    tip.focus();
    set("coach", false);
    tip.remove();
    await tick();

    expect(document.activeElement).toBe(before);
  });

  it("leaves focus where the person put it", async () => {
    const before = document.createElement("button");
    const elsewhere = document.createElement("input");
    document.body.append(before, elsewhere);
    before.focus();
    const { set } = start();

    set("coach", true);
    elsewhere.focus();
    set("coach", false);
    await tick();

    expect(document.activeElement).toBe(elsewhere);
  });

  it("falls back to the main content when the element focused before is gone", async () => {
    const before = document.createElement("button");
    const main = document.createElement("main");
    main.id = "main-content";
    main.tabIndex = -1;
    document.body.append(before, main);
    before.focus();
    const { set } = start();

    set("coach", true);
    before.remove();
    set("coach", false);
    await tick();

    expect(document.activeElement).toBe(main);
  });
});
