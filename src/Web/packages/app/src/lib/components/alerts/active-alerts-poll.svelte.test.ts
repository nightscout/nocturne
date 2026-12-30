import { render } from "vitest-browser-svelte";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  AlertRuleSeverity,
  type ActiveExcursionResponse,
  type EffectiveAlarm,
} from "@nocturne/api-client";
import { page as pageState } from "$app/state";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

/** What the server has, and what the last read of it brought. */
const server = vi.hoisted(() => ({ alerts: [] as unknown[], reads: 0 }));
let shown = $state<ActiveExcursionResponse[]>([]);

vi.mock("#lib/api/generated/alerts.generated.remote.js", () => ({
  getActiveAlerts: () =>
    remoteQuery(() => shown, {
      refresh: () => {
        server.reads++;
        shown = server.alerts as ActiveExcursionResponse[];
      },
    }),
}));
const played = vi.hoisted(() => vi.fn());
vi.mock("#lib/audio/alarm-sounds.js", async () => {
  const { fakeTrackedAlarms } = await import("#lib/test-stubs/tracked-alarms.js");
  const tracked = fakeTrackedAlarms(() => {
    played();
    return { done: Promise.resolve(), stop: () => {}, stopUpTo: () => {} };
  });
  return {
    trackAlarm: tracked.trackAlarm,
    isOutrankedByAlarm: tracked.isOutrankedByAlarm,
    stopAlarmSound: () => tracked.stopAll(),
  };
});
vi.mock("#lib/api/generated/uiSettings.generated.remote.js", () => ({
  getEffectiveAlarm: () => remoteQuery<EffectiveAlarm | undefined>(() => undefined),
}));

import AlertSurfaces from "./AlertSurfaces.svelte";

const critical: ActiveExcursionResponse = {
  id: "a",
  ruleName: "Urgent low",
  severity: AlertRuleSeverity.Critical,
  startedAt: "2026-10-20T12:00:00Z",
  activeInstances: [{ id: "inst-a" }],
  acknowledgesForEveryone: true,
};

describe("the poll of the active alerts", () => {
  let hidden = false;

  beforeEach(() => {
    vi.useFakeTimers();
    hidden = false;
    vi.spyOn(document, "hidden", "get").mockImplementation(() => hidden);
    pageState.data = { hasAccount: true, effectivePermissions: ["alerts.acknowledge"] };
    server.alerts = [];
    server.reads = 0;
    shown = [];
    played.mockClear();
  });

  afterEach(() => {
    vi.useRealTimers();
    vi.restoreAllMocks();
  });

  const hide = (value: boolean) => {
    hidden = value;
    document.dispatchEvent(new Event("visibilitychange"));
  };

  it("opens and sounds a new critical alert in a hidden tab within half a minute, once", async () => {
    const screen = await render(AlertSurfaces);
    hide(true);
    server.alerts = [critical];

    await vi.advanceTimersByTimeAsync(30_000);

    expect(screen.container.querySelector("[role=alertdialog]")).not.toBeNull();
    expect(played).toHaveBeenCalledOnce();
    await vi.advanceTimersByTimeAsync(60_000);
    expect(played).toHaveBeenCalledOnce();
  });

  it("sounds one again whose snooze ended in the hidden tab", async () => {
    server.alerts = shown = [{ ...critical, snoozedUntil: "2026-10-20T12:05:00Z" }];
    await render(AlertSurfaces);
    hide(true);
    await vi.advanceTimersByTimeAsync(30_000);
    expect(played).not.toHaveBeenCalled();

    server.alerts = [critical];
    await vi.advanceTimersByTimeAsync(30_000);

    expect(played).toHaveBeenCalledOnce();
  });

  it("reads three times as often while in view, and stops with the page", async () => {
    const screen = await render(AlertSurfaces);
    await vi.advanceTimersByTimeAsync(60_000);
    expect(server.reads).toBe(6);

    hide(true);
    await vi.advanceTimersByTimeAsync(60_000);
    expect(server.reads).toBe(8);

    await screen.unmount();
    await vi.advanceTimersByTimeAsync(60_000);
    expect(server.reads).toBe(8);
  });
});
