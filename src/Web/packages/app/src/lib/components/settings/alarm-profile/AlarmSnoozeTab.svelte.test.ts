import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { expect, test } from "vitest";
import AlarmSnoozeTab from "./AlarmSnoozeTab.svelte";
import { AlarmTriggerType } from "#lib/api/index.js";
import { createDefaultAlarmProfile } from "#lib/types/alarm-profile.js";

test("shows the snooze settings and no repeat controls", async () => {
  render(AlarmSnoozeTab, {
    profile: createDefaultAlarmProfile(AlarmTriggerType.UrgentLow),
  });

  await expect.element(page.getByText("Snooze settings")).toBeVisible();
  await expect.element(page.getByText("Default snooze")).toBeVisible();

  await expect.element(page.getByText("Re-raise")).not.toBeInTheDocument();
  await expect
    .element(page.getByText("Escalate volume"))
    .not.toBeInTheDocument();
  await expect.element(page.getByRole("switch")).not.toBeInTheDocument();
});

test("points to the alert rule for the repeat", async () => {
  render(AlarmSnoozeTab, {
    profile: createDefaultAlarmProfile(AlarmTriggerType.High),
  });

  await expect
    .element(
      page.getByRole("link", { name: "Change the repeat in the alert rule" })
    )
    .toHaveAttribute("href", expect.stringContaining("/alerts"));
});
