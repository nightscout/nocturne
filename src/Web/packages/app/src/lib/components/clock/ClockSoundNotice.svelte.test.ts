import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, vi } from "vitest";
import type { ScreenWakeLockStatus } from "#lib/utils/screen-wake-lock.svelte.js";
import type { ClockSoundStatus } from "./clock-alarm-sound.svelte.js";
import ClockSoundNotice from "./ClockSoundNotice.svelte";

async function show(props: {
  wakeLock?: ScreenWakeLockStatus;
  sound?: ClockSoundStatus;
  showsAlerts?: boolean;
}) {
  const onSoundOn = vi.fn();
  await render(ClockSoundNotice, {
    wakeLock: props.wakeLock ?? "held",
    sound: props.sound ?? "off",
    showsAlerts: props.showsAlerts ?? true,
    onSoundOn,
  });
  return onSoundOn;
}

const notice = () => page.getByTestId("clock-sound-notice");

describe("ClockSoundNotice", () => {
  it("asks for a press after a reload when the sound was on, and starts it with one press", async () => {
    const onSoundOn = await show({ sound: "restore" });

    await expect
      .element(page.getByText("The sound on this screen was on before the page loaded again."))
      .toBeVisible();
    await page.getByRole("button", { name: "Start the sound again" }).click();

    expect(onSoundOn).toHaveBeenCalledOnce();
  });

  it("asks for a press when the browser stopped the sound", async () => {
    await show({ sound: "interrupted" });

    await expect
      .element(page.getByText("The browser stopped the sound on this screen."))
      .toBeVisible();
    await expect.element(page.getByRole("button", { name: "Start the sound again" })).toBeVisible();
  });

  it("warns of a wait for the wake lock only once it lasts, not for each short gap", async () => {
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
    try {
      const view = await render(ClockSoundNotice, {
        wakeLock: "waiting",
        sound: "on",
        showsAlerts: true,
        onSoundOn: () => {},
      });
      await vi.advanceTimersByTimeAsync(3000);
      expect(notice().query()).toBeNull();

      await view.rerender({ wakeLock: "held" });
      await view.rerender({ wakeLock: "waiting" });
      await vi.advanceTimersByTimeAsync(3000);
      expect(notice().query()).toBeNull();

      await vi.advanceTimersByTimeAsync(2000);
      await expect
        .element(page.getByText("The screen can sleep. The sound stops when the screen sleeps."))
        .toBeVisible();
    } finally {
      vi.useRealTimers();
    }
  });

  it.each(["refused", "unsupported"] as const)(
    "warns at once that the sound stops when the screen sleeps, with the wake lock %s",
    async (wakeLock) => {
      await show({ sound: "on", wakeLock });

      await expect
        .element(page.getByText("The screen can sleep. The sound stops when the screen sleeps."))
        .toBeVisible();
    }
  );

  it("shows nothing while the sound is on and the screen stays on, or the sound is off", async () => {
    const first = await render(ClockSoundNotice, {
      wakeLock: "held",
      sound: "on",
      showsAlerts: true,
      onSoundOn: () => {},
    });
    expect(notice().query()).toBeNull();
    first.unmount();

    await render(ClockSoundNotice, {
      wakeLock: "refused",
      sound: "off",
      showsAlerts: true,
      onSoundOn: () => {},
    });
    expect(notice().query()).toBeNull();
  });

  it("shows nothing on a face that does not show alerts", async () => {
    await show({ sound: "restore", showsAlerts: false });

    expect(notice().query()).toBeNull();
  });
});
