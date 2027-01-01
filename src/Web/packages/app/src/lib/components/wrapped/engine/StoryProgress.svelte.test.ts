import { render } from "vitest-browser-svelte";
import { describe, expect, it } from "vitest";
import { markedBy } from "#lib/test-utils/forced-colors.js";
import StoryProgress from "./StoryProgress.svelte";

const GROUPS = [[0, 1], [2]];

describe("the bar of a Wrapped story, with forced colors", () => {
  const show = async (current: number) => {
    const view = await render(StoryProgress, { groups: GROUPS, current, progress: 0 });
    return { ...view, segments: [...view.container.querySelectorAll(".segment")] };
  };

  it("is there before any of it has played", async () => {
    const { segments, container } = await show(0);
    const bar = container.querySelector<HTMLElement>(".progress")!;
    bar.style.visibility = "hidden";

    for (const segment of segments) {
      const marked = await markedBy(segment, () => (bar.style.visibility = ""));
      expect(marked).toBeGreaterThan(0.8);
      bar.style.visibility = "hidden";
    }
  });

  it("fills the part that has played, and no other", async () => {
    const { rerender, segments } = await show(0);
    const [first, second] = segments as [Element, Element];
    const { width } = first.getBoundingClientRect();

    expect(await markedBy(first, () => rerender({ current: 1 }))).toBeGreaterThan(0.3);
    expect(await markedBy(first, () => rerender({ current: 2 }))).toBeGreaterThan(0.3);
    expect(await markedBy(second, () => rerender({ current: 1 }))).toBe(0);
    expect(first.getBoundingClientRect().width).toBe(width);
  });
});
