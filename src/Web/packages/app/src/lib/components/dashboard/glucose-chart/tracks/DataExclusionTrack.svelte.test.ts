import { render } from "vitest-browser-svelte";
import { describe, it, expect } from "vitest";
import Harness from "./DataExclusionTrackHarness.test.svelte";

const from = new Date("2026-01-01T12:00:00Z");
const to = new Date("2026-01-01T14:00:00Z");
const minutes = (m: number) => new Date(from.getTime() + m * 60_000);

const span = (id: string, start: number, end: number) => ({
  id,
  state: "UserMarked",
  startTime: minutes(start),
  endTime: minutes(end),
  displayStart: minutes(start),
  displayEnd: minutes(end),
  color: "var(--muted-foreground)",
});

function shades(container: HTMLElement) {
  return Array.from(
    container.querySelectorAll<SVGRectElement>('[data-testid="data-exclusion-span"]')
  );
}

describe("DataExclusionTrack", () => {
  it("shades each excluded span down the whole glucose lane", async () => {
    const { container } = await render(Harness, {
      from,
      to,
      spans: [span("a", 0, 30), span("b", 60, 120)],
    });

    const drawn = shades(container);
    expect(drawn).toHaveLength(2);
    const lane = container.querySelector<SVGGElement>('[data-testid="glucose-lane"]')!;
    const top = Number(lane.dataset.top);
    const bottom = Number(lane.dataset.bottom);
    const box = drawn[1].getBBox();
    expect(box.x).toBeCloseTo(200, 0);
    expect(box.width).toBeCloseTo(200, 0);
    expect(box.y).toBeCloseTo(top, 0);
    expect(box.height).toBeCloseTo(bottom - top, 0);
  });

  it("skips spans outside the chart's x domain", async () => {
    const { container } = await render(Harness, {
      from,
      to,
      spans: [span("inside", 0, 30), span("after", 150, 180)],
    });

    expect(shades(container)).toHaveLength(1);
  });

  it("draws nothing without excluded spans", async () => {
    const { container } = await render(Harness, { from, to, spans: [] });

    expect(shades(container)).toHaveLength(0);
  });
});
