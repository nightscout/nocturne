import { render } from "vitest-browser-svelte";
import { describe, expect, it } from "vitest";
import { GLUCOSE_NEUTRAL_COLOR } from "@nocturne/charts/core";
import MiniOverviewChart from "./MiniOverviewChart.svelte";

const base = new Date("2026-01-01T12:00:00Z").getTime();
const reading = (minutes: number, startsRun = false) => ({
  time: new Date(base + minutes * 60_000),
  sgv: 100 + minutes,
  color: "",
  startsRun,
});
const thresholds = {
  low: 70,
  high: 180,
  veryLow: 54,
  veryHigh: 250,
  targetLow: null,
  targetHigh: null,
};

const moveCommands = (container: HTMLElement) =>
  Array.from(container.querySelectorAll("path"))
    .filter((path) => path.closest("clipPath") === null)
    .map((path) => (path.getAttribute("d")?.match(/M/g) ?? []).length)
    .filter((moves) => moves > 0);

const draw = (data: ReturnType<typeof reading>[], areaMode: "off" | "full") =>
  render(MiniOverviewChart, {
    data,
    fullXDomain: [new Date(base), new Date(base + 65 * 60_000)],
    yDomain: [0, 300],
    thresholds,
    lineColorMode: "single",
    areaMode,
  });

describe("MiniOverviewChart line and area", () => {
  it("splits the line at a reading that starts a run", async () => {
    const { container } = await draw(
      [reading(0), reading(5), reading(60, true), reading(65)],
      "off"
    );

    await expect.poll(() => moveCommands(container)).toEqual([2]);
  });

  it("splits the area and its line at the same reading", async () => {
    const { container } = await draw(
      [reading(0), reading(5), reading(60, true), reading(65)],
      "full"
    );

    await expect.poll(() => moveCommands(container)).toEqual([2, 2]);
  });

  it("draws a run of one reading as a point, and no point for a run the line draws", async () => {
    const { container } = await draw([reading(0), reading(5), reading(60, true)], "off");

    await expect.poll(() => container.querySelectorAll("circle").length).toBe(1);
  });

  it("draws each reading of a run too short to see as a line", async () => {
    const { container } = await render(MiniOverviewChart, {
      data: [reading(0), reading(60), reading(120, true), reading(122)],
      fullXDomain: [new Date(base), new Date(base + 24 * 60 * 60_000)],
      yDomain: [0, 300],
      thresholds,
      lineColorMode: "single",
    });

    await expect.poll(() => container.querySelectorAll("circle").length).toBe(2);
  });

  it("draws no point when every run has a line", async () => {
    const { container } = await draw(
      [reading(0), reading(5), reading(60, true), reading(65)],
      "off"
    );

    await expect.poll(() => moveCommands(container)).toEqual([2]);
    expect(container.querySelectorAll("circle")).toHaveLength(0);
  });
});

describe("MiniOverviewChart while the thresholds are not known", () => {
  const drawUnknown = (
    variant: "default" | "nightscout",
    areaMode: "deviation" | "full",
    lineColorMode: "threshold" | "continuous" = "threshold"
  ) =>
    render(MiniOverviewChart, {
      data: [reading(0), reading(5), reading(60, true)],
      fullXDomain: [new Date(base), new Date(base + 65 * 60_000)],
      yDomain: [0, 300],
      thresholds: null,
      lineColorMode,
      areaMode,
      variant,
    });

  it("draws its line and its lone reading in one neutral colour, with no deviation area", async () => {
    const { container } = await drawUnknown("default", "deviation");

    await expect.poll(() => container.querySelectorAll("circle").length).toBe(1);
    expect(moveCommands(container)).toEqual([2]);
    expect(container.querySelector("circle")!.getAttribute("fill")).toBe(GLUCOSE_NEUTRAL_COLOR);
    expect(container.innerHTML).toContain(`stroke="${GLUCOSE_NEUTRAL_COLOR}"`);
    expect(container.innerHTML).not.toContain("--glucose-");
  });

  it.each(["threshold", "continuous"] as const)(
    "fills a full area in the neutral colour, with a %s line",
    async (lineColorMode) => {
      const { container } = await drawUnknown("default", "full", lineColorMode);

      await expect.poll(() => container.querySelectorAll("linearGradient").length).toBe(1);
      expect(container.innerHTML).not.toMatch(/--glucose-|oklch\(/);
    }
  );

  it("draws Nightscout's dots with no limit lines", async () => {
    const { container } = await drawUnknown("nightscout", "full");

    await expect.poll(() => container.querySelectorAll("circle").length).toBe(3);
    expect(container.querySelector('line[stroke-dasharray="3,3"]')).toBeNull();
    expect(container.innerHTML).not.toContain("--glucose-");
  });
});
