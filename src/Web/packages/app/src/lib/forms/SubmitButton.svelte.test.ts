import { render } from "vitest-browser-svelte";
import { createRawSnippet } from "svelte";
import { afterEach, describe, expect, it, vi } from "vitest";
import { motion } from "#lib/test-stubs/reduced-motion.svelte.js";
import SubmitButton from "./SubmitButton.svelte";

vi.mock("svelte/motion", async (importOriginal) => ({
  ...(await importOriginal<typeof import("svelte/motion")>()),
  prefersReducedMotion: (await import("#lib/test-stubs/reduced-motion.svelte.js"))
    .prefersReducedMotion,
}));

const children = createRawSnippet(() => ({
  render: () => "<span>Save</span>",
}));

const glazeUp = (container: Element) =>
  container.querySelector("button")!.classList.contains("disabled:opacity-100");

describe("SubmitButton glaze", () => {
  afterEach(() => {
    motion.reduced = false;
  });

  it("plays the glaze on a save", async () => {
    const { container, rerender } = await render(SubmitButton, {
      saved: 0,
      children,
    });
    expect(glazeUp(container)).toBe(false);

    await rerender({ saved: 1, children });

    await vi.waitFor(() => expect(glazeUp(container)).toBe(true));
  });

  it("returns to rest after the hold when reduced motion is switched on mid-glaze", async () => {
    const { container, rerender } = await render(SubmitButton, {
      saved: 0,
      children,
    });
    await rerender({ saved: 1, children });
    await vi.waitFor(() => expect(glazeUp(container)).toBe(true));

    motion.reduced = true;

    await vi.waitFor(() => expect(glazeUp(container)).toBe(false), {
      timeout: 4000,
    });
  });

  it("skips the glaze on a save under reduced motion", async () => {
    motion.reduced = true;
    const { container, rerender } = await render(SubmitButton, {
      saved: 0,
      children,
    });

    await rerender({ saved: 1, children });
    await new Promise((resolve) => setTimeout(resolve, 100));

    expect(glazeUp(container)).toBe(false);
  });
});
