import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect } from "vitest";
import { createRawSnippet } from "svelte";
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

describe("GlucoseValueIndicator pulse", () => {
  /** Well under the pulse's 0.6 s, so only the animation's own end can clear the class in time. */
  const BEFORE_A_TIMER = { timeout: 200 };

  function pulsesOf(element: Element) {
    return element
      .getAnimations()
      .filter((a) => a instanceof CSSAnimation && a.animationName.endsWith("pulse-once"));
  }

  it("pulses once on a value change and ends the pulse with its animation", async () => {
    const { rerender } = render(GlucoseValueIndicator, { displayValue: 170 });
    await expect.element(page.getByText("170")).toBeVisible();
    expect(page.getByText("170").element()).not.toHaveClass("pulse-once");

    await rerender({ displayValue: 171 });
    const tile = page.getByText("171");
    await expect.element(tile).toHaveClass("pulse-once");
    const pulses = pulsesOf(tile.element());
    expect(pulses).toHaveLength(1);
    pulses[0].finish();

    await expect.element(tile, BEFORE_A_TIMER).not.toHaveClass("pulse-once");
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
