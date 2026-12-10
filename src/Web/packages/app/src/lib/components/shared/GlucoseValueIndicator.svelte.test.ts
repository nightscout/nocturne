import { render } from "vitest-browser-svelte";
import { cdp, page } from "vitest/browser";
import { afterEach, describe, it, expect, vi } from "vitest";
import { createRawSnippet, tick } from "svelte";
import { GlucoseStatus } from "@nocturne/api-client";
import { getGlucoseTileVariant } from "#lib/utils/glucose-status.js";
import { GlucoseValueIndicator } from "./index";

function renderReading(status: GlucoseStatus | undefined, isStale = false) {
  render(GlucoseValueIndicator, {
    displayValue: 170,
    variant: getGlucoseTileVariant(status),
    isStale,
  });
  return page.getByText("170");
}

describe("GlucoseValueIndicator", () => {
  it.each([
    [
      GlucoseStatus.UrgentLow,
      "bg-glucose-very-low",
      "text-glucose-very-low-foreground",
    ],
    [GlucoseStatus.Low, "bg-glucose-low", "text-glucose-low-foreground"],
    [
      GlucoseStatus.InRange,
      "bg-glucose-in-range",
      "text-glucose-in-range-foreground",
    ],
    [GlucoseStatus.High, "bg-glucose-high", "text-glucose-high-foreground"],
    [
      GlucoseStatus.UrgentHigh,
      "bg-glucose-very-high",
      "text-glucose-very-high-foreground",
    ],
    [GlucoseStatus.Stale, "bg-muted", "text-muted-foreground"],
    [GlucoseStatus.Unknown, "bg-muted", "text-muted-foreground"],
  ])("fills a %s reading with %s and %s", async (status, fill, text) => {
    const tile = renderReading(status);
    await expect.element(tile).toHaveClass(fill);
    await expect.element(tile).toHaveClass(text);
  });

  it("takes its colour from the server status, not the value", async () => {
    render(GlucoseValueIndicator, {
      displayValue: 170,
      variant: getGlucoseTileVariant(GlucoseStatus.InRange),
    });
    render(GlucoseValueIndicator, {
      displayValue: 170,
      variant: getGlucoseTileVariant(GlucoseStatus.High),
    });

    const [inRange, high] = page.getByText("170").elements();
    expect(inRange).toHaveClass("bg-glucose-in-range");
    expect(high).toHaveClass("bg-glucose-high");
  });

  it("is neutral before the status for the reading has loaded", async () => {
    await expect.element(renderReading(undefined)).toHaveClass("bg-muted");
  });

  it("is neutral while stale, whatever the last status was", async () => {
    const tile = renderReading(GlucoseStatus.UrgentLow, true);
    await expect.element(tile).toHaveClass("bg-muted");
    await expect.element(tile).not.toHaveClass("bg-glucose-very-low");
  });

  it.each(["xs", "sm", "lg"] as const)(
    "holds the same height at size %s while loading as once the value arrives",
    async (size) => {
      const { container, rerender } = render(GlucoseValueIndicator, {
        displayValue: "",
        isLoading: true,
        size,
      });
      const indicator = () =>
        container.querySelector<HTMLElement>("[data-slot=glucose-value-indicator]")!;
      const loadingHeight = indicator().getBoundingClientRect().height;

      await rerender({ displayValue: 170, isLoading: false });
      await expect.element(page.getByText("170")).toBeVisible();

      expect(indicator().getBoundingClientRect().height).toBe(loadingHeight);
    }
  );
});

function animationsOf(element: Element, name: string) {
  return element
    .getAnimations()
    .filter((a) => a instanceof CSSAnimation && a.animationName.endsWith(name));
}

function endAnimation(element: Element, animation: CSSAnimation) {
  element.dispatchEvent(
    new AnimationEvent("animationend", {
      animationName: animation.animationName,
    })
  );
}

describe("GlucoseValueIndicator pulse", () => {
  afterEach(() => vi.useRealTimers());

  it("pulses once on a value change and ends the pulse with its animation", async () => {
    const { rerender } = render(GlucoseValueIndicator, { displayValue: 170 });
    await expect.element(page.getByText("170")).toBeVisible();
    expect(page.getByText("170").element()).not.toHaveClass("pulse-once");

    vi.useFakeTimers({ toFake: ["setTimeout", "setInterval"] });
    await rerender({ displayValue: 171 });
    const tile = page.getByText("171");
    expect(tile.element()).toHaveClass("pulse-once");
    const pulses = animationsOf(tile.element(), "pulse-once");
    expect(pulses).toHaveLength(1);

    // The held animation cannot end the pulse, so only a timer could clear it; the fake clock runs one at once.
    // Paused before it starts, the animation fires no animationend of its own.
    await pulses[0].ready;
    pulses[0].pause();
    vi.advanceTimersByTime(60_000);
    // A fired timer's state change reaches the DOM only after this tick.
    await tick();
    expect(tile.element()).toHaveClass("pulse-once");

    vi.useRealTimers();
    endAnimation(tile.element(), pulses[0] as CSSAnimation);
    await expect.element(tile).not.toHaveClass("pulse-once");
  });

  it("ends the pulse when loading starts, and does not replay it when loading ends", async () => {
    const { rerender } = render(GlucoseValueIndicator, { displayValue: 170 });

    await rerender({ displayValue: 171 });
    await expect.element(page.getByText("171")).toHaveClass("pulse-once");
    await rerender({ displayValue: 171, isLoading: true });
    await rerender({ displayValue: 171, isLoading: false });

    await expect.element(page.getByText("171")).toBeVisible();
    expect(page.getByText("171").element()).not.toHaveClass("pulse-once");
  });
});

describe("GlucoseValueIndicator reduced motion", () => {
  async function emulateReducedMotion(value: "reduce" | "no-preference") {
    await cdp().send("Emulation.setEmulatedMedia", {
      features: [{ name: "prefers-reduced-motion", value }],
    });
  }

  afterEach(() => cdp().send("Emulation.setEmulatedMedia", { features: [] }));

  function movesTheTile(animation: Animation) {
    const effect = animation.effect;
    if (!(effect instanceof KeyframeEffect)) throw new Error("not a keyframe animation");
    return effect
      .getKeyframes()
      .some((frame) =>
        (["transform", "scale", "translate", "rotate"] as const).some(
          (property) => frame[property] !== undefined && frame[property] !== "none"
        )
      );
  }

  it("pulses a changed value without scaling the tile, and still ends the pulse", async () => {
    await emulateReducedMotion("reduce");
    const { rerender } = render(GlucoseValueIndicator, { displayValue: 170 });
    await expect.element(page.getByText("170")).toBeVisible();

    await rerender({ displayValue: 171 });
    const tile = page.getByText("171");
    await expect.element(tile).toHaveClass("pulse-once");
    const pulses = animationsOf(tile.element(), "pulse-once");
    expect(pulses).toHaveLength(1);
    expect(movesTheTile(pulses[0])).toBe(false);

    endAnimation(tile.element(), pulses[0] as CSSAnimation);
    await expect.element(tile).not.toHaveClass("pulse-once");
  });

  it("keeps a stale and disconnected border still", async () => {
    await emulateReducedMotion("reduce");
    render(GlucoseValueIndicator, { displayValue: 170, isStale: true, isDisconnected: true });
    const tile = page.getByText("170");
    await expect.element(tile).toHaveClass("border-dashed");

    expect(tile.element().getAnimations()).toHaveLength(0);
  });

  it("flashes a stale and disconnected border when motion is allowed", async () => {
    await emulateReducedMotion("no-preference");
    render(GlucoseValueIndicator, { displayValue: 170, isStale: true, isDisconnected: true });
    const tile = page.getByText("170");
    await expect.element(tile).toHaveClass("border-dashed");

    expect(animationsOf(tile.element(), "flash-border")).toHaveLength(1);
  });

  it("scales the tile on a value change when motion is allowed", async () => {
    await emulateReducedMotion("no-preference");
    const { rerender } = render(GlucoseValueIndicator, { displayValue: 170 });
    await rerender({ displayValue: 171 });
    const tile = page.getByText("171");
    await expect.element(tile).toHaveClass("pulse-once");

    const pulses = animationsOf(tile.element(), "pulse-once");
    expect(pulses).toHaveLength(1);
    expect(movesTheTile(pulses[0])).toBe(true);
  });
});

describe("GlucoseValueIndicator background", () => {
  const background = createRawSnippet(() => ({ render: () => `<i data-testid="wash"></i>` }));
  const inRange = getGlucoseTileVariant(GlucoseStatus.InRange);

  it("lays the background under the value and keeps the range fill", async () => {
    render(GlucoseValueIndicator, { displayValue: 170, variant: inRange, background });

    await expect.element(page.getByTestId("wash")).toBeInTheDocument();
    await expect.element(page.getByText("170")).toBeInTheDocument();
    expect(page.getByText("170").element().parentElement).toHaveClass("bg-glucose-in-range");
  });

  it.each([
    ["stale", { isStale: true }],
    ["disconnected", { isDisconnected: true }],
  ])("leaves the plain look when %s", async (_, state) => {
    render(GlucoseValueIndicator, { displayValue: 170, variant: inRange, background, ...state });

    await expect.element(page.getByTestId("wash")).not.toBeInTheDocument();
  });
});

describe("GlucoseValueIndicator announcement", () => {
  const inRange = getGlucoseTileVariant(GlucoseStatus.InRange);

  it("holds a polite live region that speaks the announcement", async () => {
    render(GlucoseValueIndicator, {
      displayValue: 170,
      variant: inRange,
      announcement: "170 mg/dL, trend rising, In range",
    });

    const region = page.getByRole("status");
    await expect.element(region).toHaveTextContent("170 mg/dL, trend rising, In range");
    await expect.element(region).toHaveAttribute("aria-live", "polite");
  });

  it("holds no live region when the caller gives no announcement", async () => {
    render(GlucoseValueIndicator, { displayValue: 170, variant: inRange });

    await expect.element(page.getByText("170")).toBeVisible();
    expect(page.getByRole("status").elements()).toHaveLength(0);
  });

  it("changes the live region only when the announcement changes", async () => {
    const view = render(GlucoseValueIndicator, {
      displayValue: 170,
      variant: inRange,
      announcement: "170 mg/dL, trend rising, In range",
    });
    const region = page.getByRole("status").element();
    const writes: MutationRecord[] = [];
    const watcher = new MutationObserver((records) => writes.push(...records));
    watcher.observe(region, { childList: true, characterData: true, subtree: true });

    await view.rerender({ isStale: true });
    await tick();
    watcher.takeRecords().forEach((record) => writes.push(record));
    expect(writes).toHaveLength(0);

    await view.rerender({ displayValue: 185, announcement: "185 mg/dL, trend rising, High" });
    await expect.element(page.getByRole("status")).toHaveTextContent("185 mg/dL, trend rising, High");
    watcher.disconnect();
  });

  it("keeps the live region through loading, so the first reading is spoken", async () => {
    const view = render(GlucoseValueIndicator, { displayValue: "—", isLoading: true, announcement: "" });
    const region = page.getByRole("status").element();

    await view.rerender({
      displayValue: 170,
      isLoading: false,
      announcement: "170 mg/dL, trend stable, In range",
    });

    expect(page.getByRole("status").element()).toBe(region);
    await expect.element(page.getByRole("status")).toHaveTextContent("170 mg/dL, trend stable, In range");
  });

  it.each(["Low", "In range", "High"])("shows the range %s as text beside the value", async (label) => {
    render(GlucoseValueIndicator, { displayValue: 170, variant: inRange, rangeLabel: label });

    await expect.element(page.getByText(label, { exact: true })).toBeVisible();
  });

  it("shows no range text without a label", async () => {
    render(GlucoseValueIndicator, { displayValue: 170, variant: inRange });

    expect(page.getByText("In range").elements()).toHaveLength(0);
  });
});
