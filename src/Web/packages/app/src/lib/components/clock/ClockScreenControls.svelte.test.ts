import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, vi } from "vitest";
import type { ScreenWakeLockStatus } from "#lib/utils/screen-wake-lock.svelte.js";
import type { ClockSoundStatus } from "./clock-alarm-sound.svelte.js";
import ClockScreenControls from "./ClockScreenControls.svelte";

function show(props: { wakeLock?: ScreenWakeLockStatus; sound?: ClockSoundStatus; showsAlerts?: boolean }) {
  const onSoundOn = vi.fn();
  const onSoundOff = vi.fn();
  render(ClockScreenControls, {
    wakeLock: props.wakeLock ?? "held",
    sound: props.sound ?? "off",
    showsAlerts: props.showsAlerts ?? true,
    onSoundOn,
    onSoundOff,
  });
  return { onSoundOn, onSoundOff };
}

describe("ClockScreenControls: the screen's wake lock", () => {
  it("says the screen stays on while the clock holds a wake lock", async () => {
    show({ wakeLock: "held" });

    await expect.element(page.getByText("Screen stays on")).toBeVisible();
  });

  it("says plainly that a browser without a wake lock lets the screen sleep", async () => {
    show({ wakeLock: "unsupported" });

    await expect.element(page.getByTestId("clock-wake-lock")).toHaveAttribute("data-state", "unsupported");
    await expect.element(page.getByText(/This browser cannot keep the screen on\./)).toBeVisible();
  });

  it("says the browser refused the wake lock", async () => {
    show({ wakeLock: "refused" });

    await expect
      .element(page.getByText(/The browser did not let the clock keep the screen on\./))
      .toBeVisible();
  });

  it("says nothing while it waits for the wake lock", async () => {
    show({ wakeLock: "waiting" });

    await expect.element(page.getByRole("button", { name: /Sound on this screen/ })).toBeVisible();
    expect(page.getByTestId("clock-wake-lock").query()).toBeNull();
  });
});

describe("ClockScreenControls: sound on this screen", () => {
  it("offers to turn the sound on, and turns it on with one press", async () => {
    const { onSoundOn } = show({ sound: "off" });
    const toggle = page.getByRole("button", { name: /Sound on this screen/ });

    await expect.element(toggle).toHaveAttribute("aria-pressed", "false");
    await toggle.click();

    expect(onSoundOn).toHaveBeenCalledOnce();
  });

  it("shows the sound is on, and turns it off with one press", async () => {
    const { onSoundOff } = show({ sound: "on" });
    const toggle = page.getByRole("button", { name: /Sound on this screen/ });

    await expect.element(toggle).toHaveAttribute("aria-pressed", "true");
    await toggle.click();

    expect(onSoundOff).toHaveBeenCalledOnce();
  });

  it("says when the browser cannot play sound, in place of the button", async () => {
    show({ sound: "unavailable" });

    await expect.element(page.getByText("This browser cannot play sound.")).toBeVisible();
    expect(page.getByRole("button", { name: /Sound on this screen/ }).query()).toBeNull();
  });

  it("offers no sound on a face that does not show alerts", async () => {
    show({ showsAlerts: false });

    await expect.element(page.getByText("Screen stays on")).toBeVisible();
    expect(page.getByRole("button", { name: /Sound on this screen/ }).query()).toBeNull();
  });
});
