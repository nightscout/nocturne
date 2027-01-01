import { render } from "vitest-browser-svelte";
import { cdp, page, userEvent } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, onTestFinished, vi } from "vitest";
import { flushSync, type ComponentProps } from "svelte";
import { page as pageState } from "$app/state";
import {
  AlertConditionType,
  AlertRuleSeverity,
  type ActiveExcursionResponse,
} from "@nocturne/api-client";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { painted, scrollPageTo } from "#lib/test-utils/glucose-bar.js";

let active = $state<ActiveExcursionResponse[]>([]);
const calls = vi.hoisted(() => ({
  acknowledged: [] as string[],
  snoozed: [] as unknown[],
  /** Holds each answer of the server back. */
  held: null as Promise<void> | null,
}));

vi.mock("#lib/api/generated/alerts.generated.remote.js", () => ({
  getActiveAlerts: () => remoteQuery(() => active),
  acknowledgeExcursion: ({ excursionId }: { excursionId: string }) => {
    calls.acknowledged.push(excursionId);
    return { updates: () => calls.held ?? Promise.resolve() };
  },
  snoozeInstance: (request: unknown) => {
    calls.snoozed.push(request);
    return { updates: () => calls.held ?? Promise.resolve() };
  },
  markSeen: () => Promise.resolve(),
}));

import Harness from "./AlertBarHarness.test.svelte";

const root = document.documentElement;
const alert = (
  id: string,
  more: Partial<ActiveExcursionResponse> = {}
): ActiveExcursionResponse => ({
  id,
  ruleName: `Rule ${id}`,
  severity: AlertRuleSeverity.Warning,
  conditionType: AlertConditionType.Threshold,
  startedAt: new Date(Date.now() - 180_000).toISOString(),
  acknowledgesForEveryone: true,
  activeInstances: [{ id: `instance-${id}` }],
  ...more,
});

const bar = () => document.querySelector<HTMLElement>('[data-slot="alert-bar"]')!;
const row = (id: string) => bar().querySelector<HTMLElement>(`[data-alert="${id}"]`)!;
const answer = (id: string) => row(id).querySelector<HTMLButtonElement>("[data-answer] button")!;
const shown = (element: Element) => element.getBoundingClientRect().height > 0;
const snoozes = () =>
  [...bar().querySelectorAll<HTMLElement>("[aria-label^=Snooze]")].filter(shown).length;
const closed = () => bar().hasAttribute("data-closed");
const below = () => bar().getBoundingClientRect().bottom;
const middle = (element: Element) => {
  const { left, top, width, height } = element.getBoundingClientRect();
  return { x: left + width / 2, y: top + height / 2 };
};

/** The mouse of the browser, at a place on the screen whatever is there. */
async function mouse(type: "mousePressed" | "mouseReleased", at: { x: number; y: number }) {
  const frame = window.frameElement?.getBoundingClientRect() ?? {
    left: 0,
    top: 0,
    width: innerWidth,
  };
  const scale = frame.width / innerWidth;
  const place = { x: frame.left + at.x * scale, y: frame.top + at.y * scale };
  await cdp().send("Input.dispatchMouseEvent", { type, ...place, button: "left", clickCount: 1 });
}
async function press(at: { x: number; y: number }) {
  await mouse("mousePressed", at);
  await mouse("mouseReleased", at);
}
const settled = () => new Promise((resolve) => setTimeout(resolve, 550));

/** As long as the buttons of an alert that came or moved take no press. */
const SETTLE_MS = 500;
/**
 * The time of the bar then passes only with {@link pass}, and with each look of `vi.waitFor`. A test
 * of a press that comes too early would otherwise make it too late on a machine that is slow.
 */
const holdTime = () => vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
const pass = (ms: number) => vi.advanceTimersByTime(ms);
/** Waits for a slide of the bar, which goes on while its time is held. */
const slid = () =>
  Promise.all(
    bar()
      .getAnimations()
      .map((slide) => slide.finished)
  );

async function mount(props: ComponentProps<typeof Harness> = {}) {
  const screen = await render(Harness, props);
  await document.fonts.ready;
  await painted();
  await painted();
  return screen;
}

beforeEach(async () => {
  window.scrollTo(0, 0);
  pageState.data = {
    hasAccount: true,
    effectivePermissions: ["alerts.readwrite", "alerts.acknowledge"],
  };
  calls.acknowledged = [];
  calls.snoozed = [];
  calls.held = null;
  active = [alert("a")];
  await page.viewport(390, 844);
});
afterEach(() => {
  vi.useRealTimers();
  root.style.fontSize = "";
  window.scrollTo(0, 0);
});

describe("the alert bar on a phone", () => {
  it.each([
    [390, 844, 100],
    [320, 568, 100],
    [390, 844, 200],
    [320, 568, 200],
  ])(
    "closes to one row with the answer, and opens at the top again: %i x %i px, text %i %%",
    async (width, height, size) => {
      await page.viewport(width, height);
      root.style.fontSize = `${size}%`;
      active = [alert("a", { ruleName: "Very low glucose overnight" }), alert("b")];
      await mount({ above: 40 });
      expect(snoozes()).toBe(8);
      const whole = bar().offsetHeight;
      const place = page.getByTestId("control").element().getBoundingClientRect().top + scrollY;

      for (let y = 0; y <= whole + 120; y += 8) {
        await scrollPageTo(y);
        const { left, right, top, bottom } = answer("a").getBoundingClientRect();
        expect(bar().getBoundingClientRect().height, `at ${y}`).toBeCloseTo(whole, 0);
        expect(
          page.getByTestId("control").element().getBoundingClientRect().top + scrollY,
          "nothing jumps"
        ).toBeCloseTo(place, 0);
        if (!closed()) continue;
        expect(top).toBeGreaterThanOrEqual(0);
        expect(bottom).toBeLessThanOrEqual(below());
        expect(left).toBeGreaterThanOrEqual(0);
        expect(right).toBeLessThanOrEqual(width);
        const name = row("a").querySelector("[data-testid=alert-name]")!.getBoundingClientRect();
        expect(name.top).toBeGreaterThanOrEqual(0);
        expect(name.bottom).toBeLessThanOrEqual(below());
        expect(name.width).toBeGreaterThan(80);
        expect(name.right <= left || name.bottom <= top, "the answer covers no words").toBe(true);
        const [word] = row("a").querySelectorAll(".uppercase");
        const severity = word!.getBoundingClientRect();
        expect(severity.right <= left || severity.bottom <= top).toBe(true);
      }
      expect(closed()).toBe(true);
      expect(snoozes()).toBe(0);
      expect(shown(row("b"))).toBe(false);
      await expect
        .element(page.getByTestId("more-alerts").first())
        .toHaveTextContent("1 more alert");
      if (size === 100 && width === 390) expect(below()).toBeCloseTo(49, 0);
      expect(parseFloat(root.style.getPropertyValue("--alert-bar-height"))).toBeCloseTo(below(), 0);

      await scrollPageTo(0);
      expect(closed()).toBe(false);
      expect(snoozes()).toBe(8);
    }
  );

  it("stays below the chrome of the page", async () => {
    await mount({ chrome: 56, above: 56 });
    await scrollPageTo(600);
    expect(below()).toBeCloseTo(56 + 49, 0);
  });

  it("shows the alert that alarms first, then the highest, then the oldest", async () => {
    const at = (minutes: number) => new Date(Date.now() - minutes * 60_000).toISOString();
    active = [
      alert("info", { severity: AlertRuleSeverity.Info, startedAt: at(60) }),
      alert("snoozed", {
        severity: AlertRuleSeverity.Critical,
        startedAt: at(50),
        snoozedUntil: at(-10),
      }),
      alert("new", { startedAt: at(1) }),
      alert("old", { startedAt: at(5) }),
    ];
    await mount();
    await scrollPageTo(900);
    const lead = () => [...bar().querySelectorAll<HTMLElement>("[data-alert]")].filter(shown);
    expect(lead().map((it) => it.dataset.alert)).toEqual(["old"]);
  });

  it("is one row already on a phone on its side, and keeps the snooze times", async () => {
    await page.viewport(667, 375);
    await mount();
    await scrollPageTo(600);
    expect(closed()).toBe(false);
    expect(snoozes()).toBe(4);
    expect(below()).toBeLessThanOrEqual(50);
  });

  it("covers no control that gets the focus, and does not move the page for its own", async () => {
    await mount();
    await scrollPageTo(1600);
    (page.getByTestId("control").element() as HTMLElement).focus();
    await painted();
    await painted();
    const control = page.getByTestId("control").element().getBoundingClientRect();
    expect(control.top).toBeGreaterThanOrEqual(below());

    // One that is under the bar is on the screen, but not in view.
    await scrollPageTo(scrollY + control.top - 5);
    (document.activeElement as HTMLElement).blur();
    (page.getByTestId("control").element() as HTMLElement).focus();
    await painted();
    await painted();
    expect(
      page.getByTestId("control").element().getBoundingClientRect().top
    ).toBeGreaterThanOrEqual(below());

    const y = scrollY;
    answer("a").focus();
    await painted();
    await painted();
    expect(scrollY).toBe(y);
  });

  it("opens for the keyboard, which can reach the snooze times", async () => {
    active = [alert("a"), alert("b")];
    await mount();
    await scrollPageTo(600);
    expect(closed()).toBe(true);
    (page.getByTestId("before").element() as HTMLElement).focus({ preventScroll: true });
    await userEvent.keyboard("{Shift>}{Tab}{/Shift}");
    await vi.waitFor(() => expect(closed()).toBe(false));
    const { top, bottom } = bar().getBoundingClientRect();
    expect(top).toBe(0);
    expect(parseFloat(root.style.getPropertyValue("--alert-bar-height"))).toBeCloseTo(bottom, 0);
    await userEvent.keyboard("{Shift>}{Tab}{/Shift}");
    const focused = document.activeElement as HTMLElement;
    expect(focused.getAttribute("aria-label")!.startsWith("Snooze for")).toBe(true);
    expect(focused.getBoundingClientRect().top).toBeGreaterThanOrEqual(0);

    focused.blur();
    await vi.waitFor(() => expect(closed()).toBe(true));
  });
});

describe("the alert bar on a desktop", () => {
  it.each([1440, 768])("stays whole at %i px", async (width) => {
    await page.viewport(width, 900);
    await mount({ chrome: 30, above: 30 });
    await scrollPageTo(900);
    expect(closed()).toBe(false);
    expect(snoozes()).toBe(4);
    expect(bar().getBoundingClientRect().top).toBe(30);
  });

  it("closes when it takes more than a quarter of the screen", async () => {
    await page.viewport(1024, 400);
    active = ["a", "b", "c", "d"].map((id) => alert(id));
    await mount();
    await scrollPageTo(900);
    expect(closed()).toBe(true);
    expect(below()).toBeLessThan(60);
  });
});

describe("the page around the alert bar", () => {
  it("does not move at its end when an alert changes or the window does", async () => {
    active = [alert("a"), alert("b")];
    await mount({ rest: 1400 });
    await scrollPageTo(root.scrollHeight);
    // Not every browser moves the page back when what is above the reader changes its size.
    root.style.setProperty("overflow-anchor", "none");
    onTestFinished(() => void root.style.removeProperty("overflow-anchor"));
    const seen = () => page.getByTestId("control").element().getBoundingClientRect().top;
    const before = seen();
    active = [alert("a", { ruleName: "Another name" }), alert("b")];
    flushSync();
    await painted();
    await painted();
    expect(seen()).toBeCloseTo(before, 0);
    window.dispatchEvent(new Event("resize"));
    await painted();
    expect(seen()).toBeCloseTo(before, 0);
  });

  it("keeps each control that the keyboard is on in a bar that is larger than half the screen", async () => {
    await page.viewport(320, 568);
    root.style.fontSize = "200%";
    active = ["a", "b", "c"].map((id) => alert(id));
    await mount();
    await scrollPageTo(2200);
    (page.getByTestId("before").element() as HTMLElement).focus({ preventScroll: true });
    const reached = new Set<string>();
    for (let i = 0; i < 15; i++) {
      await userEvent.keyboard("{Shift>}{Tab}{/Shift}");
      await painted();
      await painted();
      const on = document.activeElement!;
      if (!bar().contains(on)) break;
      const box = on.getBoundingClientRect();
      const frame = bar().getBoundingClientRect();
      expect(box.top).toBeGreaterThanOrEqual(frame.top - 0.5);
      expect(box.bottom).toBeLessThanOrEqual(frame.bottom + 0.5);
      expect(frame.bottom).toBeLessThanOrEqual(568 / 2 + 1);
      reached.add(`${on.closest<HTMLElement>("[data-alert]")!.dataset.alert} ${on.ariaLabel}`);
    }
    expect(reached.size).toBeGreaterThanOrEqual(5);
  });

  it("scrolls to a control after a bar that is taller than the screen", async () => {
    await page.viewport(320, 568);
    root.style.fontSize = "200%";
    active = ["a", "b", "c"].map((id) => alert(id));
    await mount();
    expect(bar().offsetHeight).toBeGreaterThan(568 - 100);
    (page.getByTestId("before").element() as HTMLElement).focus();
    await painted();
    await painted();
    const { top, bottom } = page.getByTestId("before").element().getBoundingClientRect();
    expect(bottom).toBeLessThanOrEqual(568);
    expect(top).toBeGreaterThanOrEqual(below() - 0.5);
  });

  it("stays open for the mouse when the keyboard has opened it", async () => {
    await mount();
    await scrollPageTo(600);
    (page.getByTestId("before").element() as HTMLElement).focus({ preventScroll: true });
    await userEvent.keyboard("{Shift>}{Tab}{/Shift}");
    await vi.waitFor(() => expect(snoozes()).toBe(4));
    await settled();
    const at = middle(bar().querySelector('[aria-label="Snooze for 5 minutes"]')!);
    await mouse("mousePressed", at);
    await painted();
    await painted();
    await mouse("mouseReleased", at);
    await vi.waitFor(() => expect(calls.snoozed).toHaveLength(1));
  });

  it("takes a press after a scroll in the bar that the keyboard has opened", async () => {
    await page.viewport(320, 568);
    root.style.fontSize = "200%";
    active = ["a", "b", "c"].map((id) => alert(id));
    await mount();
    await scrollPageTo(2200);
    (page.getByTestId("before").element() as HTMLElement).focus({ preventScroll: true });
    await userEvent.keyboard("{Shift>}{Tab}{/Shift}");
    await vi.waitFor(() => expect(bar().hasAttribute("data-held")).toBe(true));
    await settled();
    bar().scrollTop -= 60;
    await painted();
    await painted();
    const at = [...bar().querySelectorAll("button")]
      .map(middle)
      .find(({ y }) => y > 40 && y < below() - 40)!;
    await mouse("mousePressed", at);
    await painted();
    await painted();
    await mouse("mouseReleased", at);
    await vi.waitFor(() => expect(calls.acknowledged.length + calls.snoozed.length).toBe(1));
  });

  it("settles rows that something above them has moved", async () => {
    holdTime();
    active = [alert("a"), alert("b")];
    const { rerender } = await mount();
    pass(SETTLE_MS);
    const at = middle(answer("b"));
    await rerender({ above: row("a").offsetHeight });
    await painted();
    await painted();
    await press(at);
    await painted();
    expect(calls.acknowledged).toEqual([]);
  });

  it("has its size when the text gets larger while the page is open", async () => {
    await mount();
    await scrollPageTo(900);
    root.style.fontSize = "200%";
    await vi.waitFor(() => {
      const { top } = row("a").getBoundingClientRect();
      expect(answer("a").offsetHeight).toBe(64);
      expect(top).toBeGreaterThanOrEqual(-0.5);
    });
    expect(row("a").getBoundingClientRect().height).toBeCloseTo(below() - 1, 0);
  });

  it("slides with the header, and measures where it ends", async () => {
    const { rerender } = await mount({ chrome: 56, above: 56, slides: true });
    await scrollPageTo(600);
    await rerender({ chrome: 0 });
    await scrollPageTo(620);
    expect(bar().getAnimations().length).toBeGreaterThan(0);
    await vi.waitFor(() => expect(below()).toBeCloseTo(49, 0));
  });
});

describe("a press on the alert bar", () => {
  beforeEach(() => void holdTime());

  it("answers one time from the closed row", async () => {
    await mount();
    await scrollPageTo(600);
    pass(SETTLE_MS);
    await press(middle(answer("a")));
    await expect.poll(() => calls.acknowledged).toEqual(["a"]);
  });

  it("answers one time for two fast presses", async () => {
    let done = () => {};
    calls.held = new Promise((resolve) => (done = resolve));
    await mount();
    pass(SETTLE_MS);
    const at = middle(answer("a"));
    await press(at);
    await press(at);
    done();
    await painted();
    expect(calls.acknowledged).toEqual(["a"]);
  });

  it("counts when the bar closes under it, for the alert it began on", async () => {
    await mount();
    pass(SETTLE_MS);
    const button = answer("a");
    const before = middle(button);
    await mouse("mousePressed", before);
    await scrollPageTo(60);
    expect(closed()).toBe(true);
    expect(answer("a")).toBe(button);
    await mouse("mouseReleased", middle(button));
    await expect.poll(() => calls.acknowledged).toEqual(["a"]);
  });

  it("does not become an answer when a snooze time was under it", async () => {
    await mount();
    pass(SETTLE_MS);
    const snooze = bar().querySelector('[aria-label="Snooze for 1 hour"]')!;
    await mouse("mousePressed", middle(snooze));
    await scrollPageTo(60);
    await mouse("mouseReleased", middle(answer("a")));
    await painted();
    expect(calls).toMatchObject({ acknowledged: [], snoozed: [] });
  });

  it("does not reach a higher alert that takes the row, and reaches it a moment later", async () => {
    await mount();
    await scrollPageTo(600);
    pass(SETTLE_MS);
    const at = middle(answer("a"));
    active = [
      alert("urgent", { severity: AlertRuleSeverity.Critical, silencedAt: undefined }),
      alert("a"),
    ];
    flushSync();
    await painted();
    expect(shown(row("urgent"))).toBe(true);
    await press(at);
    await painted();
    expect(calls.acknowledged).toEqual([]);
    pass(SETTLE_MS);
    await press(at);
    await expect.poll(() => calls.acknowledged).toEqual(["urgent"]);
  });

  it("still counts at once for an alert that stays in its place", async () => {
    await mount();
    await scrollPageTo(600);
    pass(SETTLE_MS);
    const at = middle(answer("a"));
    active = [alert("a"), alert("later", { severity: AlertRuleSeverity.Info })];
    flushSync();
    await painted();
    await press(at);
    await expect.poll(() => calls.acknowledged).toEqual(["a"]);
  });

  it("does not reach the next alert when the one it was for ends", async () => {
    await page.viewport(1440, 900);
    active = [alert("a"), alert("b")];
    await mount();
    pass(SETTLE_MS);
    const at = middle(answer("a"));
    active = [alert("b")];
    flushSync();
    await painted();
    await press(at);
    await painted();
    expect(calls.acknowledged).toEqual([]);
  });

  it.each([true, false])(
    "does not reach the next alert with a second fast tap, below a header that slides: %s",
    async (slides) => {
      active = [alert("a"), alert("b")];
      const { rerender } = await mount({ chrome: slides ? 56 : 0, slides });
      await scrollPageTo(600);
      pass(SETTLE_MS);
      const at = middle(answer("a"));
      await press(at);
      await expect.poll(() => calls.acknowledged).toEqual(["a"]);
      if (slides) await rerender({ chrome: 0 });
      active = [alert("b")];
      flushSync();
      for (let i = 0; i < 3; i++) {
        await press(middle(answer("b")));
        await press(at);
        await painted();
      }
      await slid();
      pass(SETTLE_MS - 1);
      await press(middle(answer("b")));
      await painted();
      expect(calls.acknowledged).toEqual(["a"]);
      pass(1);
      await press(middle(answer("b")));
      await expect.poll(() => calls.acknowledged).toEqual(["a", "b"]);
    }
  );

  it("does not answer a first alert that appears under it", async () => {
    active = [];
    await mount();
    await scrollPageTo(600);
    active = [alert("a")];
    flushSync();
    await painted();
    expect(answer("a").ariaDisabled).toBe("true");
    await press(middle(answer("a")));
    await painted();
    expect(calls.acknowledged).toEqual([]);
    pass(SETTLE_MS);
    expect(answer("a").ariaDisabled).toBeNull();
  });

  it("that began too early does not count, however long it lasts", async () => {
    active = [];
    await mount();
    active = [alert("a")];
    flushSync();
    await painted();
    const at = middle(answer("a"));
    await mouse("mousePressed", at);
    pass(SETTLE_MS);
    await mouse("mouseReleased", at);
    await painted();
    expect(calls.acknowledged).toEqual([]);
  });

  it("of a finger that began too early does not count, also when another finger ends", async () => {
    active = [];
    await mount();
    active = [alert("a")];
    flushSync();
    await painted();
    // The click of a tap goes to what is under the finger at its end, unlike that of a mouse.
    const send = (type: string, pointerId: number) =>
      answer("a").dispatchEvent(new PointerEvent(type, { pointerId, bubbles: true, detail: 1 }));
    const click = () =>
      answer("a").dispatchEvent(new MouseEvent("click", { bubbles: true, detail: 1 }));
    send("pointerdown", 1);
    send("pointerup", 2);
    pass(SETTLE_MS);
    send("pointerup", 1);
    click();
    await painted();
    expect(calls.acknowledged).toEqual([]);

    send("pointerdown", 3);
    send("pointerup", 3);
    click();
    await expect.poll(() => calls.acknowledged).toEqual(["a"]);
  });

  it("from the keyboard is not held back", async () => {
    await page.viewport(1440, 900);
    active = [alert("a"), alert("b")];
    await mount();
    active = [alert("b")];
    flushSync();
    await painted();
    answer("b").focus();
    await userEvent.keyboard("{Enter}");
    await expect.poll(() => calls.acknowledged).toEqual(["b"]);
  });

  it("snoozes its own alert", async () => {
    active = [alert("a"), alert("b")];
    await mount();
    pass(SETTLE_MS);
    await press(middle(row("b").querySelector('[aria-label="Snooze for 15 minutes"]')!));
    await expect
      .poll(() => calls.snoozed)
      .toEqual([{ instanceId: "instance-b", request: { minutes: 15 } }]);
  });
});

describe("what a screen reader hears", () => {
  const spoken = () => document.querySelector("span[role=alert]")!.textContent!;

  it("is each alert one time, whatever form the bar has", async () => {
    await mount();
    await vi.waitFor(() => expect(spoken()).toBe("Warning: Rule a"));
    const heard: string[] = [];
    const watch = new MutationObserver(() => heard.push(spoken()));
    watch.observe(document.querySelector("span[role=alert]")!, {
      childList: true,
      characterData: true,
      subtree: true,
    });
    await scrollPageTo(600);
    active = [alert("a"), alert("b", { severity: AlertRuleSeverity.Info })];
    await vi.waitFor(() => expect(heard).toEqual(["Info: Rule b"]));
    active = [alert("a", { snoozedUntil: new Date(Date.now() + 60_000).toISOString() })];
    flushSync();
    await painted();
    active = [alert("a"), alert("b", { severity: AlertRuleSeverity.Info })];
    await scrollPageTo(0);
    await painted();
    watch.disconnect();
    expect(heard.filter(Boolean)).toEqual(["Info: Rule b"]);
  });

  it("is an alert that was quiet, when it starts to alarm", async () => {
    active = [alert("a", { heldByDoNotDisturb: true })];
    await mount();
    expect(spoken()).toBe("");
    active = [alert("a")];
    await vi.waitFor(() => expect(spoken()).toBe("Warning: Rule a"));
  });

  it("is a second alert with the same words too", async () => {
    await mount();
    const first = document.querySelector("span[role=alert] > span")!;
    active = [alert("a"), alert("b", { ruleName: "Rule a" })];
    await vi.waitFor(() =>
      expect(document.querySelector("span[role=alert] > span")).not.toBe(first)
    );
    expect(spoken()).toBe("Warning: Rule a");
  });

  it("leaves a critical alert to its full screen", async () => {
    active = [alert("a", { severity: AlertRuleSeverity.Critical })];
    await mount();
    expect(spoken()).toBe("");
  });
});

it("leaves nothing behind when the last alert ends", async () => {
  await mount();
  await scrollPageTo(600);
  active = [];
  await vi.waitFor(() => expect(bar()).toBeNull());
  expect(root.style.getPropertyValue("--alert-bar-height")).toBe("");
  expect(getComputedStyle(root).scrollPaddingTop).toMatch(/auto|0px/);
});
