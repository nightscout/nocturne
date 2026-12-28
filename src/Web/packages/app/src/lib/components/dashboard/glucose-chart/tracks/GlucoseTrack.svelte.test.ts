import { render } from "vitest-browser-svelte";
import { afterEach, describe, it, expect } from "vitest";
import { glucoseRangePalette } from "#lib/stores/appearance-store.svelte.js";
import Harness from "./GlucoseTrackHarness.test.svelte";

/**
 * These tests lock down the rendering contract of GlucoseTrack:
 *
 * - threshold/continuous line modes emit a stroke gradient with 10 stops
 * - single-color mode emits no stroke gradient
 * - area modes emit an additional fill gradient
 * - point rendering can be force-disabled via showPoints={false}
 *
 * Counts of <linearGradient> and <stop> elements are asserted (not just presence), so a regression
 * that emits an extra gradient or fewer stops is caught.
 */

function gradients(container: HTMLElement): NodeListOf<SVGLinearGradientElement> {
  return container.querySelectorAll("linearGradient");
}

function stopsIn(grad: SVGLinearGradientElement): NodeListOf<SVGStopElement> {
  return grad.querySelectorAll("stop");
}

describe("GlucoseTrack rendering contract", () => {
  it("threshold + areaMode=off renders exactly one stroke gradient with 10 stops", async () => {
    const { container } = await render(Harness, {
      lineColorMode: "threshold",
      areaMode: "off",
      showPoints: false,
    });

    const grads = gradients(container);
    expect(grads.length).toBe(1);
    expect(stopsIn(grads[0]).length).toBe(10);
  });

  it("threshold + areaMode=baseline renders two gradients (stroke + fill)", async () => {
    const { container } = await render(Harness, {
      lineColorMode: "threshold",
      areaMode: "baseline",
      showPoints: false,
    });

    const grads = gradients(container);
    expect(grads.length).toBe(2);
  });

  it("single + areaMode=off renders zero gradients", async () => {
    const { container } = await render(Harness, {
      lineColorMode: "single",
      areaMode: "off",
      showPoints: false,
    });

    expect(gradients(container).length).toBe(0);
  });

  it("single + areaMode=deviation renders one fill-only gradient", async () => {
    const { container } = await render(Harness, {
      lineColorMode: "single",
      areaMode: "deviation",
      showPoints: false,
    });

    expect(gradients(container).length).toBe(1);
  });

  it("continuous mode renders one gradient with 10 spectrum stops", async () => {
    const { container } = await render(Harness, {
      lineColorMode: "continuous",
      areaMode: "off",
      showPoints: false,
    });

    const grads = gradients(container);
    expect(grads.length).toBe(1);
    expect(stopsIn(grads[0]).length).toBe(10);
  });

  it("continuous mode stop offsets ascend, so the browser does not collapse them onto the first", async () => {
    const { container } = await render(Harness, {
      lineColorMode: "continuous",
      areaMode: "off",
      showPoints: false,
    });

    const offsets = [...stopsIn(gradients(container)[0])].map((s) =>
      Number(s.getAttribute("offset"))
    );
    for (let i = 1; i < offsets.length; i++) {
      expect(offsets[i]).toBeGreaterThan(offsets[i - 1]);
    }
  });

  it("pins the stroke gradient to the plot area rather than the whole SVG", async () => {
    const { container } = await render(Harness, {
      lineColorMode: "threshold",
      areaMode: "off",
      showPoints: false,
    });

    const grad = gradients(container)[0];
    expect(grad.getAttribute("y1")).toBe("0");
    expect(grad.getAttribute("y2")).not.toContain("%");
  });

  it("full area mode renders a fill at one opacity throughout", async () => {
    const { container } = await render(Harness, {
      lineColorMode: "single",
      areaMode: "full",
      showPoints: false,
    });

    const colors = [...stopsIn(gradients(container)[0])].map((s) => s.getAttribute("stop-color"));
    expect(new Set(colors).size).toBe(1);
  });

  it("showPoints={false} suppresses point circles", async () => {
    const { container } = await render(Harness, {
      lineColorMode: "single",
      areaMode: "off",
      showPoints: false,
    });

    // layerchart Points renders <circle> elements per data point. With
    // showPoints={false} we expect none of those data circles.
    const circles = container.querySelectorAll("circle");
    expect(circles.length).toBe(0);
  });

  it("outlines the readings the sensor marked invalid even with points off", async () => {
    const { container } = await render(Harness, {
      lineColorMode: "single",
      areaMode: "off",
      showPoints: false,
      invalidGlucoseData: [
        { time: new Date("2026-01-01T12:02:00Z"), sgv: 40, color: "" },
        { time: new Date("2026-01-01T12:07:00Z"), sgv: 42, color: "" },
      ],
    });

    await expect.poll(() => container.querySelectorAll("circle.stroke-foreground").length).toBe(2);
  });

  it("uses pointColor as a single-colour override when pointColorMode is omitted", async () => {
    // Locks DWIM behaviour in `effectivePointMode`: passing `pointColor`
    // without `pointColorMode` flips points to "single" mode so the
    // explicit colour is actually used (otherwise it would fall through
    // to threshold/continuous and silently ignore `pointColor`).
    const { container } = await render(Harness, {
      lineColorMode: "threshold",
      areaMode: "off",
      showPoints: true,
      pointColor: "rgb(100, 150, 200)",
    });

    const circles = Array.from(container.querySelectorAll("circle"));
    expect(circles.length).toBeGreaterThanOrEqual(3);
    for (const c of circles) {
      expect(c.getAttribute("fill")).toBe("rgb(100, 150, 200)");
    }
  });

  it("fills each point colored by range with the color of its own reading", async () => {
    const readings = [48, 60, 120, 220, 300];
    const { container } = await render(Harness, {
      lineColorMode: "single",
      pointColorMode: "threshold",
      areaMode: "off",
      showPoints: true,
      glucoseData: readings.map((sgv, i) => ({
        time: new Date(Date.UTC(2026, 0, 1, 12, i * 5)),
        sgv,
        color: "",
      })),
    });

    await expect
      .poll(() =>
        Array.from(container.querySelectorAll("circle")).map((c) => c.getAttribute("fill"))
      )
      .toEqual([
        "var(--glucose-very-low)",
        "var(--glucose-low)",
        "var(--glucose-in-range)",
        "var(--glucose-high)",
        "var(--glucose-very-high)",
      ]);
  });

  it("renders points when showPoints is explicitly true", async () => {
    // Guards against an inverted-boolean regression in
    // effectiveShowPoints' density fallback (`showPoints ?? density < 0.5`).
    const { container } = await render(Harness, {
      lineColorMode: "single",
      areaMode: "off",
      showPoints: true,
    });

    const circles = container.querySelectorAll("circle");
    expect(circles.length).toBeGreaterThanOrEqual(3);
  });

  describe("with the distinct range palette", () => {
    afterEach(() => glucoseRangePalette.forget());

    it("continuous mode strokes the range colours, not the oklch spectrum", async () => {
      glucoseRangePalette.current = "clarity";
      const { container } = await render(Harness, {
        lineColorMode: "continuous",
        areaMode: "off",
        showPoints: false,
      });

      const colors = [...stopsIn(gradients(container)[0])].map(
        (s) => s.getAttribute("stop-color") ?? ""
      );
      expect(colors.some((c) => c.startsWith("oklch("))).toBe(false);
      expect(colors.every((c) => c.includes("--glucose-"))).toBe(true);
      expect(colors.length).toBeGreaterThan(5);
      expect(colors.some((c) => c.startsWith("color-mix(in oklch"))).toBe(true);
    });

    it("continuous points are filled from the range colours", async () => {
      glucoseRangePalette.current = "clarity";
      const { container } = await render(Harness, {
        lineColorMode: "continuous",
        areaMode: "off",
        showPoints: true,
      });

      const fills = Array.from(container.querySelectorAll("circle")).map(
        (c) => c.getAttribute("fill") ?? ""
      );
      expect(fills.length).toBeGreaterThanOrEqual(3);
      for (const fill of fills) expect(fill).toContain("--glucose-");
    });

    it("the theme palette keeps the oklch spectrum", async () => {
      const { container } = await render(Harness, {
        lineColorMode: "continuous",
        areaMode: "off",
        showPoints: true,
      });

      const colors = [...stopsIn(gradients(container)[0])].map(
        (s) => s.getAttribute("stop-color") ?? ""
      );
      expect(colors.every((c) => c.startsWith("oklch("))).toBe(true);
      for (const c of container.querySelectorAll("circle")) {
        expect(c.getAttribute("fill")).toMatch(/^oklch\(/);
      }
    });
  });

  describe("runs", () => {
    const base = new Date("2026-01-01T12:00:00Z").getTime();
    const reading = (minutes: number, sgv: number, startsRun = false) => ({
      time: new Date(base + minutes * 60_000),
      sgv,
      color: "",
      startsRun,
    });
    const domainFrom = (fromMinutes: number, minutes: number): [Date, Date] => [
      new Date(base + fromMinutes * 60_000),
      new Date(base + (fromMinutes + minutes) * 60_000),
    ];
    const withGap = [
      reading(0, 100),
      reading(5, 110),
      reading(10, 120),
      reading(60, 130, true),
      reading(65, 140),
      reading(70, 150),
    ];
    const moveCommands = (container: HTMLElement) =>
      Array.from(container.querySelectorAll("path"))
        .filter((path) => path.closest("clipPath") === null)
        .map((path) => path.getAttribute("d") ?? "")
        .filter((d) => d.startsWith("M"))
        .map((d) => (d.match(/M/g) ?? []).length);

    it("draws the line as one segment without a mark", async () => {
      const { container } = await render(Harness, {
        lineColorMode: "single",
        areaMode: "off",
        showPoints: false,
        glucoseData: withGap.map((p) => ({ ...p, startsRun: false })),
      });

      await expect.poll(() => moveCommands(container)).toEqual([1]);
    });

    it("splits the line into two segments at a marked run start", async () => {
      const { container } = await render(Harness, {
        lineColorMode: "single",
        areaMode: "off",
        showPoints: false,
        glucoseData: withGap,
      });

      await expect.poll(() => moveCommands(container)).toEqual([2]);
    });

    it("splits the area, and its outline, at the same run start", async () => {
      const { container } = await render(Harness, {
        lineColorMode: "single",
        areaMode: "full",
        showPoints: false,
        glucoseData: withGap,
      });

      await expect.poll(() => moveCommands(container)).toEqual([2, 2]);
    });

    it("keeps a run of one reading as a point when points are hidden, and draws none otherwise", async () => {
      const lone = [
        reading(0, 100),
        reading(5, 110),
        reading(10, 120),
        reading(60, 130, true),
        reading(120, 140, true),
      ];
      const hidden = await render(Harness, {
        lineColorMode: "single",
        areaMode: "off",
        showPoints: false,
        glucoseData: lone,
      });

      await expect.poll(() => hidden.container.querySelectorAll("circle").length).toBe(2);
    });

    it("moves the point of a run of one reading when the domain changes", async () => {
      const screen = await render(Harness, {
        lineColorMode: "single",
        areaMode: "off",
        showPoints: false,
        glucoseData: [reading(0, 100), reading(60, 110), reading(120, 130, true)],
        xDomain: domainFrom(0, 240),
      });
      const xs = () =>
        [...screen.container.querySelectorAll("circle")].map((c) => Number(c.getAttribute("cx")));

      await expect.poll(() => xs().length).toBe(1);
      const [middle] = xs();
      expect(middle).toBeGreaterThan(0);

      await screen.rerender({ xDomain: domainFrom(60, 240) });
      await expect.poll(() => xs()[0]).toBeCloseTo(middle / 2);
      expect(xs()).toHaveLength(1);
    });

    it("draws no point of a run with a line when points are hidden", async () => {
      const { container } = await render(Harness, {
        lineColorMode: "single",
        areaMode: "off",
        showPoints: false,
        glucoseData: withGap,
      });

      await expect.poll(() => moveCommands(container)).toEqual([2]);
      expect(container.querySelectorAll("circle").length).toBe(0);
    });

    it("draws each reading of a run shorter than a dot in its own colour, and none zoomed in", async () => {
      const glucoseData = [
        reading(0, 100),
        reading(60, 110),
        reading(120, 60, true),
        reading(125, 120),
        reading(200, 100, true),
        reading(260, 110),
      ];
      const screen = await render(Harness, {
        lineColorMode: "threshold",
        areaMode: "off",
        showPoints: false,
        glucoseData,
        xDomain: domainFrom(0, 24 * 60),
      });
      const fills = () =>
        [...screen.container.querySelectorAll("circle")].map((c) => c.getAttribute("fill"));

      await expect.poll(() => fills().length).toBe(2);
      expect(fills()[0]).not.toBe(fills()[1]);

      await screen.rerender({ xDomain: domainFrom(110, 30) });
      await expect.poll(() => fills().length).toBe(0);
    });

    it.each([true, false])(
      "draws no point for a long run cut near its end (visibleOnly %s)",
      async (visibleOnly) => {
        const glucoseData = [
          ...Array.from({ length: 181 }, (_, minute) => reading(minute, 100)),
          reading(400, 130, true),
        ];
        const { container } = await render(Harness, {
          lineColorMode: "single",
          areaMode: "off",
          showPoints: false,
          visibleOnly,
          glucoseData,
          xDomain: domainFrom(179, 24 * 60),
        });

        // The one point is the reading alone after the gap.
        await expect.poll(() => container.querySelectorAll("circle").length).toBe(1);
      }
    );

    it("still draws the reading that starts a run as a point", async () => {
      const { container } = await render(Harness, {
        lineColorMode: "single",
        areaMode: "off",
        showPoints: true,
        glucoseData: withGap,
      });

      await expect.poll(() => container.querySelectorAll("circle").length).toBe(withGap.length);
    });
  });
});
