import { flushSync, hydrate, unmount } from "svelte";
import { render } from "vitest-browser-svelte";
import { afterEach, describe, expect, it, vi } from "vitest";
import AppLogo from "./AppLogo.svelte";
import { FALLBACK_LOGO } from "./logo-src";

let cleanUp: (() => void) | undefined;
afterEach(() => {
  cleanUp?.();
  cleanUp = undefined;
});

describe("AppLogo", () => {
  it("shows the fallback for a logo that does not load", async () => {
    const { container } = await render(AppLogo, { props: { icon: "no-such-logo.png" } });

    await vi.waitFor(() =>
      expect(container.querySelector("img")?.getAttribute("src")).toBe(FALLBACK_LOGO)
    );
  });

  it("shows the fallback for a logo that failed before the page hydrated", async () => {
    const target = document.createElement("div");
    const img = document.createElement("img");
    target.append(document.createComment("["), img, document.createComment("]"));
    target.insertBefore(document.createComment("[-1"), img);
    target.insertBefore(document.createComment("]"), target.lastChild);
    await new Promise((resolve) => {
      img.onerror = resolve;
      img.src = "/logos/no-such-logo.png";
      document.body.append(target);
    });
    img.onerror = null;

    const app = hydrate(AppLogo, { target, props: { icon: "no-such-logo.png" } });
    cleanUp = () => {
      void unmount(app);
      target.remove();
    };
    flushSync();

    await vi.waitFor(() =>
      expect(target.querySelector("img")?.getAttribute("src")).toBe(FALLBACK_LOGO)
    );
    // The server's own element: a mismatch would mount a new one, whose load fails after hydration.
    expect(target.querySelector("img")).toBe(img);
  });
});
