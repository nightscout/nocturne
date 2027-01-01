import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { render } from "vitest-browser-svelte";
import { userEvent } from "vitest/browser";
import type { Component } from "svelte";
import { GoalOutcome } from "@nocturne/api-client";
import { makeGoal, makeProgress } from "#lib/components/goals/goal-fixtures.js";
import { ComparisonRow } from "@nocturne/charts";
import GoalPin from "#lib/components/goals/GoalPin.svelte";
import HourBandStrip from "#lib/components/reports/hourly-patterns/HourBandStrip.svelte";
import SpanLane from "#lib/components/therapy-timeline/SpanLane.svelte";
import VersionRibbon from "#lib/components/therapy-timeline/VersionRibbon.svelte";
import GoalSummary from "#lib/components/goals/GoalSummary.svelte";
import Swatch from "#lib/components/reports/custom/workspace/Swatch.svelte";
import TooltipHarness from "./tooltip-background/TooltipHarness.test.svelte";
import ColorFocusRange from "#lib/components/reports/year-overview/ColorFocusRange.test-harness.svelte";
import ColorSwatchInput from "#lib/components/reports/year-overview/ColorSwatchInput.svelte";
import { forceColors, markAround, painted, still } from "#lib/test-utils/forced-colors.js";

/** The color painted at a place in `el`, as shares of its width and height. */
function colorAt(el: Element, image: ImageData, [x, y]: readonly [number, number]): number[] {
  const box = el.getBoundingClientRect();
  const at =
    (Math.floor(box.top + box.height * y) * image.width + Math.floor(box.left + box.width * x)) * 4;
  return [...image.data.slice(at, at + 3)];
}

const PLACES = [
  [0.5, 0.5],
  [0.3, 0.3],
  [0.7, 0.7],
] as const;
const colorsIn = (el: Element, image: ImageData) => PLACES.map((at) => colorAt(el, image, at));

const shown = async (component: Component<never>, props: object, selector: string) => {
  const { container } = await render(component, { props: props as never });
  container.style.padding = "20px";
  return [...container.querySelectorAll(selector)];
};

describe("a color key with forced colors", () => {
  beforeEach(() => document.head.append(still));
  afterEach(async () => {
    still.remove();
    await forceColors(false);
  });

  const solid = { kind: "solid", color: "rgb(30, 150, 252)" };
  it.each<[string, Component<never>, object, string, number]>([
    ["one color", Swatch, { swatch: solid }, "span", 1],
    ["colored by range", Swatch, { swatch: { kind: "glucose" } }, "span", 1],
    ["hatched", Swatch, { swatch: { ...solid, texture: "insulin-temp-basal" } }, "span", 1],
    ["a color to choose", ColorSwatchInput, { color: solid.color, label: "" }, "span", 1],
    ["the scale", ColorFocusRange, {}, "[data-testid=color-focus-track]", 1],
    ["an hour in range", HourBandStrip, { bands: { aboveTightTarget: 100 } }, "span[style]", 1],
    ["the bar of a goal", GoalPin, { goal: makeGoal() }, "[data-testid=goal-pin-fill]", 1],
    [
      "a change between two periods",
      ComparisonRow,
      { label: "", aText: "", bText: "", deltaText: "", bar: "up", barWidth: 40, verdict: "worse" },
      "[data-testid=comparison-bar]",
      1,
    ],
    [
      "a stretch of time",
      SpanLane,
      {
        label: "",
        xDomain: [0, 100],
        spans: [{ id: "a", label: "", startMills: 10, endMills: 60, color: solid.color }],
      },
      "[title]",
      1,
    ],
    [
      "a version of a profile",
      VersionRibbon,
      {
        versions: [{ startMills: 0, endMills: 100 }],
        range: [0, 100],
        changes: [],
        glucose: null,
        window: null,
        selectedChange: null,
      },
      "[title]",
      1,
    ],
    ["the ends of the scale", ColorFocusRange, {}, "[data-testid^=color-range-]", 2],
  ])("keeps its color: %s", async (_, component, props, selector, count) => {
    const keys = await shown(component, props, selector);
    expect(keys).toHaveLength(count);
    await forceColors(false);
    const before = await painted();
    await forceColors("light");
    const after = await painted();

    for (const key of keys) {
      // A translucent color lies on a little less there, so it is not the same to the last step.
      const [was, is] = [before, after].map((image) => colorsIn(key, image).flat());
      expect(Math.max(...was!.map((channel, i) => Math.abs(channel - is![i]!)))).toBeLessThan(10);
      expect(Math.min(...is!)).toBeLessThan(200);
    }
  });

  it("keeps the color of the dot in a tooltip of LayerChart", async () => {
    await forceColors("light");
    await render(TooltipHarness, { color: solid.color });
    const area = document.querySelector("[data-testid=hit-area]")!;
    const { left, top } = area.getBoundingClientRect();
    const at = { clientX: left + 60, clientY: top + 60, bubbles: true };
    area.dispatchEvent(new PointerEvent("pointermove", at));
    await expect.poll(() => document.querySelector(".lc-tooltip-item-color")).not.toBeNull();
    const dot = document.querySelector(".lc-tooltip-item-color")!;

    await expect
      .poll(async () => colorAt(dot, await painted(), [0.5, 0.5]))
      .toEqual([30, 150, 252]);
  });

  it("shows a goal that is met apart from one that is not", async () => {
    await forceColors("light");
    const heads = await Promise.all(
      [true, false].map(async (met) => {
        const [head] = await shown(
          GoalSummary as Component<never>,
          {
            goal: makeGoal({
              progress: makeProgress({ met, outcome: met ? GoalOutcome.Met : GoalOutcome.NotMet }),
            }),
          },
          "[data-testid=goal-terms] > span"
        );
        return head!;
      })
    );
    const image = await painted();

    expect(heads.map((head) => colorAt(head, image, [0.5, 0.5])[0])).toEqual([0, 255]);
  });

  it.each(["light", "dark"] as const)(
    "leaves the edge and the focus of a control to the %s palette",
    async (palette) => {
      const [control] = await shown(
        ColorSwatchInput as Component<never>,
        { color: solid.color, label: "" },
        "span"
      );
      await forceColors(palette);
      const unfocused = await painted();
      const edge = colorAt(control!, unfocused, [0.5, 0.05]);
      expect(edge.every((channel) => (palette === "light" ? channel < 50 : channel > 205))).toBe(
        true
      );

      await userEvent.keyboard("{Tab}");

      expect(document.activeElement).toBe(control!.querySelector("input"));
      expect(markAround(control!, unfocused, await painted())).toBeGreaterThan(1.2);
    }
  );
});
