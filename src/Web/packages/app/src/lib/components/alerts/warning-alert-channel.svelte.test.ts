import { render } from "vitest-browser-svelte";
import { expect, it, vi } from "vitest";
import { page as pageState } from "$app/state";
import { AlarmUrgency, AlertRuleSeverity } from "@nocturne/api-client";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { stopAlarmSound, trackAlarm } from "#lib/audio/alarm-sounds.js";

const reads = vi.hoisted(() => ({ count: 0 }));

vi.mock("#lib/api/generated/alerts.generated.remote.js", () => ({
  getActiveAlerts: () =>
    remoteQuery(() => [{ id: "cut-off", ruleName: "High", severity: AlertRuleSeverity.Warning }]),
}));
vi.mock("#lib/api/generated/uiSettings.generated.remote.js", () => ({
  getEffectiveAlarm: () =>
    remoteQuery(() => ({ profile: { id: "low" }, fire: true, playSound: true, soundId: "bell" }), {
      refresh: () => {
        reads.count++;
        return Promise.resolve();
      },
    }),
}));

import Harness from "./WarningAlertSoundHarness.test.svelte";

it("plays a warning again after the critical alert that cut it off, on the real channel", async () => {
  pageState.data = { hasAccount: true, effectivePermissions: ["alerts.read"] };
  await render(Harness);
  await expect.poll(() => reads.count).toBe(1);
  const critical = trackAlarm();
  critical.play(null, { urgency: AlarmUrgency.Urgent, untilStopped: true });

  // Longer than the player takes to notice that the warning was cut off.
  await new Promise((resolve) => setTimeout(resolve, 4_000));
  expect(reads.count).toBe(1);
  critical.lower();

  await expect.poll(() => reads.count).toBe(2);
  stopAlarmSound();
});
