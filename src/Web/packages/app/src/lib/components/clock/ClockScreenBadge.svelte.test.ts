import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect } from "vitest";
import { ClockScreenState } from "@nocturne/api-client";
import ClockScreenBadge from "./ClockScreenBadge.svelte";

describe("ClockScreenBadge", () => {
  it("says a showing screen is on", async () => {
    await render(ClockScreenBadge, {
      screen: { state: ClockScreenState.On, lastSeenAt: new Date().toISOString() },
    });

    await expect.element(page.getByText("On now")).toBeVisible();
  });

  it("counts the screens when more than one is on", async () => {
    await render(ClockScreenBadge, { screen: { state: ClockScreenState.On, screensOn: 2 } });

    await expect.element(page.getByText("On now on 2 screens")).toBeVisible();
  });

  it("says a hidden screen is asleep", async () => {
    await render(ClockScreenBadge, {
      screen: { state: ClockScreenState.Asleep, lastSeenAt: new Date().toISOString() },
    });

    await expect.element(page.getByText("Screen asleep")).toBeVisible();
  });

  it("says when a screen that went away was last seen", async () => {
    const threeHoursAgo = new Date(Date.now() - 3 * 60 * 60_000).toISOString();
    await render(ClockScreenBadge, {
      screen: { state: ClockScreenState.Away, lastSeenAt: threeHoursAgo },
    });

    await expect.element(page.getByText(/Last seen 3\s?h/)).toBeVisible();
  });

  it("says a face no screen has opened is not opened yet", async () => {
    await render(ClockScreenBadge, { screen: { state: ClockScreenState.Never } });

    await expect.element(page.getByText("Not opened yet")).toBeVisible();
  });

  it("shows nothing while the status is not known", async () => {
    const { container } = await render(ClockScreenBadge, {});

    expect(container.textContent?.trim()).toBe("");
    expect(page.getByText("Not opened yet").query()).toBeNull();
  });
});
