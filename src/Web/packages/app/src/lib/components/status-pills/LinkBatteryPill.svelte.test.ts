import { render } from "vitest-browser-svelte";
import { describe, it, expect } from "vitest";
import LinkBatteryPill from "./LinkBatteryPill.svelte";

describe("LinkBatteryPill", () => {
  it("renders the link battery voltage to two decimals with a V suffix", async () => {
    const { container } = await render(LinkBatteryPill, {
      voltage: 2.934,
      lastSyncMills: Date.now(),
    });
    expect(container.textContent).toContain("Link");
    expect(container.textContent).toContain("2.93 V");
    expect(container.textContent).not.toContain("not current");
  });

  it("shows the age of a voltage the pump reported long ago", async () => {
    const { container } = await render(LinkBatteryPill, {
      voltage: 2.934,
      lastSyncMills: Date.now() - 3 * 3_600_000,
    });
    expect(container.textContent).toContain("2.93 V · 3h ago");
    expect(container.textContent).toContain("(not current)");
  });
});
