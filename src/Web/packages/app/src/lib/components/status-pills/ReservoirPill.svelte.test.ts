import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, it, expect, vi } from "vitest";

const server = vi.hoisted(() => ({ aheadMs: 0 }));
vi.mock("#lib/stores/current-glucose-status.svelte.js", async (importOriginal) => ({
  ...(await importOriginal<typeof import("#lib/stores/current-glucose-status.svelte.js")>()),
  serverTime: (now: number) => now + server.aheadMs,
}));

import ReservoirPill from "./ReservoirPill.svelte";

const NOW = Date.UTC(2026, 5, 14, 9, 30);
const MINUTE = 60_000;

const pillValue = () =>
  document.querySelector("[data-pill-value]")?.textContent?.replace(/\s+/g, " ").trim();

describe("ReservoirPill", () => {
  beforeEach(() => vi.useFakeTimers({ now: NOW, toFake: ["Date", "setInterval"] }));
  afterEach(() => {
    server.aheadMs = 0;
    vi.useRealTimers();
  });

  it("renders reservoir units to one decimal with a U suffix", async () => {
    const { container } = await render(ReservoirPill, { reservoir: 42.34, atMills: NOW });
    expect(container.textContent).toContain("Reservoir");
    expect(pillValue()).toBe("42.3 U");
  });

  it("shows a value as current for ten minutes after the pump reported", async () => {
    await render(ReservoirPill, { reservoir: 60, atMills: NOW - 10 * MINUTE });
    expect(pillValue()).toBe("60.0 U");
  });

  it("shows the age of an older value, and that it is not current", async () => {
    await render(ReservoirPill, { reservoir: 60, atMills: NOW - 24 * 60 * MINUTE });
    expect(pillValue()).toBe("60.0 U · yesterday (not current)");
  });

  it("stops showing a held value as current when the pump goes silent", async () => {
    await render(ReservoirPill, { reservoir: 60, atMills: NOW });
    expect(pillValue()).toBe("60.0 U");

    vi.advanceTimersByTime(11 * MINUTE);

    await vi.waitFor(() => expect(pillValue()).toBe("60.0 U · 11m ago (not current)"));
  });

  it.each([
    ["slow", 30, 0, "60.0 U · 30m ago (not current)"],
    ["fast", -30, -30, "60.0 U"],
  ])(
    "takes the age from the server's clock on a device whose clock is %s",
    async (_name, serverAhead, reported, shown) => {
      server.aheadMs = serverAhead * MINUTE;
      await render(ReservoirPill, { reservoir: 60, atMills: NOW + reported * MINUTE });
      expect(pillValue()).toBe(shown);
    }
  );

  it("does not show a value of unknown age as current", async () => {
    await render(ReservoirPill, { reservoir: 60, atMills: null });
    expect(pillValue()).toBe("60.0 U · age unknown (not current)");
  });

  it("gives the time of the last report in its details while the value is current", async () => {
    await render(ReservoirPill, { reservoir: 60, atMills: NOW - 3 * MINUTE });
    await page.getByRole("button", { name: /Reservoir level/ }).click();
    await expect.element(page.getByText("Last report")).toBeVisible();
    await expect.element(page.getByText(/3m ago/)).toBeVisible();
  });
});
