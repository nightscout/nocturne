import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { EffectiveAlarm } from "#lib/api/index.js";

const mocks = vi.hoisted(() => ({
  read: vi.fn(),
  play: vi.fn(),
  stop: vi.fn(),
}));

vi.mock("#lib/audio/alarm-sounds.js", async () => {
  const { fakeTrackedAlarms } = await import("#lib/test-stubs/tracked-alarms.js");
  const tracked = fakeTrackedAlarms((soundId, options) => mocks.play(soundId, options));
  return {
    trackAlarm: tracked.trackAlarm,
    isOutrankedByAlarm: tracked.isOutrankedByAlarm,
    stopAlarmSound: () => {
      mocks.stop();
      tracked.stopAll();
    },
  };
});
vi.mock("#lib/api/generated/uiSettings.generated.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getEffectiveAlarm: () => {
      let current: unknown;
      return remoteQuery(() => current, {
        refresh: async () => {
          current = await mocks.read();
        },
      });
    },
  };
});

import * as alarmState from "#lib/stores/alarm-state.svelte.js";
import AlarmOverlays from "./AlarmOverlays.svelte";

const jane = { id: "jane", name: "Jane Doe", phone: "+1 555-0123" };

const answer = (overrides: Partial<EffectiveAlarm> = {}): EffectiveAlarm => ({
  profile: {
    id: "urgent",
    audio: { enabled: true, soundId: "alarm-urgent" },
    snooze: { defaultMinutes: 5, options: [5] },
  },
  fire: true,
  playSound: true,
  emergencyContacts: [jane],
  ...overrides,
});

const urgentEvent = { level: "urgent", title: "Urgent low" };

let behind: HTMLButtonElement;

describe("AlarmOverlays", () => {
  beforeEach(() => {
    mocks.read.mockReset();
    mocks.play.mockReset().mockReturnValue({
      done: Promise.resolve(),
      stop: vi.fn(),
      stopUpTo: vi.fn(),
    });
    mocks.stop.mockReset();
    behind = document.createElement("button");
    behind.textContent = "Page behind";
    document.body.append(behind);
  });

  afterEach(() => {
    alarmState.clear();
    alarmState.closeEmergencyContacts();
    behind.remove();
  });

  async function raise(effective: EffectiveAlarm) {
    mocks.read.mockResolvedValue(effective);
    await render(AlarmOverlays);
    await alarmState.trigger(urgentEvent);
  }

  async function tabNeverReachesThePageBehind() {
    for (let i = 0; i < 6; i++) {
      await userEvent.tab();
      expect(document.activeElement).not.toBe(behind);
    }
  }

  async function keystrokesInFlightPressNothing() {
    await userEvent.keyboard("{Enter}");
    await userEvent.keyboard(" ");
  }

  it("starts focus on the heading, so a keystroke in flight presses nothing, and keeps Tab in the alarm", async () => {
    await raise(answer());

    await expect.element(page.getByRole("heading", { name: "Urgent low" })).toHaveFocus();
    mocks.stop.mockClear();
    await keystrokesInFlightPressNothing();

    expect(mocks.stop).not.toHaveBeenCalled();
    expect(alarmState.getIsSnoozed()).toBe(false);
    expect(alarmState.getEmergencyView()).toBeNull();
    await expect.element(page.getByRole("button", { name: "Dismiss alarm" })).toBeVisible();

    await userEvent.tab();
    await expect.element(page.getByRole("button", { name: "Emergency contacts" })).toHaveFocus();
    await tabNeverReachesThePageBehind();
  });

  it("shows a less urgent alarm as a banner in the urgent alarm's dialog and keeps the dialog's controls", async () => {
    await raise(answer());
    mocks.play.mockClear();

    await alarmState.trigger({ level: "warn", title: "High" });

    const banner = page.getByRole("status");
    await expect.element(banner).toMatchTextContent("Other alarm: High");
    await expect.element(page.getByRole("heading", { name: "Urgent low" })).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Dismiss alarm" })).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Emergency contacts" })).toBeVisible();
    expect(mocks.play).not.toHaveBeenCalled();

    await page.getByRole("button", { name: "Dismiss High" }).click();

    await expect.element(banner).not.toBeInTheDocument();
    await expect.element(page.getByRole("heading", { name: "Urgent low" })).toBeVisible();
    expect(alarmState.getIsSnoozed()).toBe(false);
  });

  it("starts the emergency view's focus on its heading, so a keystroke in flight presses nothing", async () => {
    await raise(answer());
    await page.getByRole("button", { name: "Emergency contacts" }).click();

    await expect.element(page.getByRole("heading", { name: "Emergency contacts" })).toHaveFocus();
    await keystrokesInFlightPressNothing();

    await expect.element(page.getByRole("button", { name: "Close emergency view" })).toBeVisible();

    await userEvent.tab();
    await expect.element(page.getByRole("link", { name: "+1 555-0123" })).toHaveFocus();
    await tabNeverReachesThePageBehind();
  });

  it("stops the sound and shows the contacts until the view is closed", async () => {
    await raise(answer());
    mocks.stop.mockClear();

    await page.getByRole("button", { name: "Emergency contacts" }).click();

    expect(mocks.stop).toHaveBeenCalled();
    await expect.element(page.getByText("Jane Doe")).toBeVisible();
    await expect.element(page.getByRole("link", { name: "+1 555-0123" })).toBeVisible();
    await expect
      .element(page.getByRole("button", { name: "Dismiss alarm" }))
      .not.toBeInTheDocument();
    await tabNeverReachesThePageBehind();

    await page.getByRole("button", { name: "Close emergency view" }).click();

    await expect.element(page.getByText("Jane Doe")).not.toBeInTheDocument();
    await expect
      .element(page.getByRole("button", { name: "Dismiss alarm" }))
      .not.toBeInTheDocument();
  });

  it("keeps the contacts on screen when the alarm is cleared from elsewhere", async () => {
    await raise(answer());
    await page.getByRole("button", { name: "Emergency contacts" }).click();

    alarmState.clear();

    await expect.element(page.getByText("Jane Doe")).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Close emergency view" })).toBeVisible();
  });

  it("hides the Emergency button when there are no contacts", async () => {
    await raise(answer({ emergencyContacts: [] }));

    await expect.element(page.getByRole("button", { name: "Dismiss alarm" })).toBeVisible();
    await expect
      .element(page.getByRole("button", { name: "Emergency contacts" }))
      .not.toBeInTheDocument();
  });

  it("shows no alarm and plays no sound when the answer says alarms are off", async () => {
    await raise(answer({ fire: false }));

    await expect
      .element(page.getByRole("button", { name: "Dismiss alarm" }))
      .not.toBeInTheDocument();
    expect(mocks.play).not.toHaveBeenCalled();
  });

  it("shows the alarm without its sound when the answer mutes it", async () => {
    await raise(answer({ playSound: false }));

    await expect.element(page.getByRole("button", { name: "Dismiss alarm" })).toBeVisible();
    expect(mocks.play).not.toHaveBeenCalled();
  });
});
