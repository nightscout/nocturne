import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it } from "vitest";
import { restingStyle } from "#lib/test-stubs/resting-style.js";
import SegmentedHarness from "./SegmentedHarness.test.svelte";

function colorOf(className: string): string {
  const probe = document.createElement("span");
  probe.className = className;
  document.body.append(probe);
  const color = getComputedStyle(probe).color;
  probe.remove();
  return color;
}

describe("a segmented toggle group", () => {
  // Muted foreground on the muted track is 4.4:1 in light, under AA; in dark it is 5.6:1. The selected chip is
  // about 1.1:1 on the track, so its ring, at 4.4:1, and its weight mark it.
  it.each([
    ["light", "text-foreground"],
    ["dark", "text-muted-foreground"],
  ])(
    "sets the unselected option in a colour that reads on the track, and marks the selected one, in %s",
    async (scheme, expected) => {
      document.documentElement.classList.toggle("dark", scheme === "dark");
      try {
        await render(SegmentedHarness);
        const unselected = page.getByRole("radio", { name: "Review" });
        await expect.element(unselected).toHaveAttribute("aria-checked", "false");

        expect((await restingStyle(unselected.element())).color).toBe(colorOf(expected));
        const selected = await restingStyle(page.getByRole("radio", { name: "Now" }).element());
        expect(Number(selected.fontWeight)).toBeGreaterThanOrEqual(600);
        expect(Number(getComputedStyle(unselected.element()).fontWeight)).toBeLessThan(600);
        expect(selected.boxShadow).toContain(colorOf("text-muted-foreground"));
      } finally {
        document.documentElement.classList.remove("dark");
      }
    }
  );
});
