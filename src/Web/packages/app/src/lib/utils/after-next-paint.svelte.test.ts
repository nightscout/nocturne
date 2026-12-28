import { afterEach, describe, expect, it, vi } from "vitest";
import { afterNextPaint } from "./after-next-paint";

describe("afterNextPaint", () => {
  afterEach(() => vi.restoreAllMocks());

  function withoutFrames() {
    vi.spyOn(window, "requestAnimationFrame").mockReturnValue(1);
    const visibility = vi.spyOn(document, "visibilityState", "get").mockReturnValue("visible");
    return () => {
      visibility.mockReturnValue("hidden");
      document.dispatchEvent(new Event("visibilitychange"));
    };
  }

  it("runs once when the document is hidden before the frame it waits for", async () => {
    const hide = withoutFrames();
    const work = vi.fn();
    afterNextPaint(work);
    await new Promise((resolve) => setTimeout(resolve, 20));
    expect(work).not.toHaveBeenCalled();

    hide();
    hide();
    await vi.waitFor(() => expect(work).toHaveBeenCalledOnce());
  });

  it("does not run after it is cancelled", async () => {
    const hide = withoutFrames();
    const work = vi.fn();
    afterNextPaint(work)();
    hide();
    await new Promise((resolve) => setTimeout(resolve, 20));
    expect(work).not.toHaveBeenCalled();
  });
});
