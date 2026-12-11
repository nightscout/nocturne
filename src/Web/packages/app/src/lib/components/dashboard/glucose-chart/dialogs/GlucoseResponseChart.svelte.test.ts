import { render } from "vitest-browser-svelte";
import { describe, expect, it } from "vitest";
import GlucoseResponseChart from "./GlucoseResponseChart.svelte";

const base = new Date("2026-01-01T12:00:00Z").getTime();
const reading = (minutes: number, startsRun = false) => ({
  time: new Date(base + minutes * 60_000),
  sgv: 100 + minutes,
  color: "",
  startsRun,
});

const moveCommands = (container: HTMLElement) =>
  Array.from(container.querySelectorAll("path.stroke-glucose-in-range")).map(
    (path) => (path.getAttribute("d")?.match(/M/g) ?? []).length
  );

const draw = (glucoseData: ReturnType<typeof reading>[]) =>
  render(GlucoseResponseChart, {
    glucoseData,
    centerTime: new Date(base + 30 * 60_000),
    highThreshold: 180,
    lowThreshold: 70,
    glucoseUnits: "mg/dl",
  });

describe("GlucoseResponseChart line", () => {
  it("draws one segment through readings with no run start", async () => {
    const { container } = draw([reading(0), reading(5), reading(10), reading(15)]);

    await expect.poll(() => moveCommands(container)).toEqual([1]);
  });

  it("splits the line at a reading that starts a run", async () => {
    const { container } = draw([reading(0), reading(5), reading(60, true), reading(65)]);

    await expect.poll(() => moveCommands(container)).toEqual([2]);
  });
});
