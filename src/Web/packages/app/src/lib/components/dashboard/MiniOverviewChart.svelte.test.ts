import { render } from "vitest-browser-svelte";
import { describe, expect, it } from "vitest";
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

  it("draws no point when every run has a line", async () => {
    const { container } = await draw(
      [reading(0), reading(5), reading(60, true), reading(65)],
      "off"
    );

    await expect.poll(() => moveCommands(container)).toEqual([2]);
    expect(container.querySelectorAll("circle")).toHaveLength(0);
  });
});
