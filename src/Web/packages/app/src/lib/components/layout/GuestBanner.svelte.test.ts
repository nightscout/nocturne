import { afterEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import GuestBanner from "./GuestBanner.svelte";

describe("GuestBanner", () => {
  afterEach(() => {
    vi.useRealTimers();
  });

  it("counts the access down as the minutes pass, and not before a minute has passed", async () => {
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval", "Date"] });
    const expiresAt = new Date(Date.now() + 2 * 60 * 60_000 + 15_000).toISOString();
    await render(GuestBanner, { props: { expiresAt } });
    await expect.element(page.getByText("2h remaining", { exact: true })).toBeVisible();

    await vi.advanceTimersByTimeAsync(59_000);
    await expect.element(page.getByText("2h remaining", { exact: true })).toBeVisible();

    await vi.advanceTimersByTimeAsync(1_000);
    await expect.element(page.getByText("1h 59m remaining")).toBeVisible();
  });

  it("says the access has expired once its time has passed", async () => {
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval", "Date"] });
    await render(GuestBanner, {
      props: { expiresAt: new Date(Date.now() + 90_000).toISOString() },
    });
    await expect.element(page.getByText("1m remaining")).toBeVisible();

    await vi.advanceTimersByTimeAsync(120_000);

    await expect.element(page.getByText("Expired")).toBeVisible();
  });

  it("holds no timer once it is gone", async () => {
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval", "Date"] });
    const screen = await render(GuestBanner, {
      props: { expiresAt: new Date(Date.now() + 3_600_000).toISOString() },
    });
    await expect.element(page.getByText("1h remaining", { exact: true })).toBeVisible();
    expect(vi.getTimerCount()).toBe(1);

    await screen.unmount();

    expect(vi.getTimerCount()).toBe(0);
  });
});
