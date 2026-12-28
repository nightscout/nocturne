import { render } from "vitest-browser-svelte";
import { cdp, page } from "vitest/browser";
import { describe, it, expect, vi, beforeEach } from "vitest";
import { flushSync } from "svelte";
import { page as pageState } from "$app/state";
import {
  AlertConditionType,
  AlertActorKind,
  type ActiveExcursionResponse,
} from "@nocturne/api-client";
import { formatDateTimeCompact } from "#lib/utils/formatting.js";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

let activeAlerts = $state<ActiveExcursionResponse[]>([]);
const seenCalls: { ids: unknown[]; refused: boolean } = vi.hoisted(() => ({
  ids: [],
  refused: false,
}));
const snoozes: { calls: unknown[] } = vi.hoisted(() => ({ calls: [] }));

vi.mock("#lib/api/generated/alerts.generated.remote.js", () => ({
  getActiveAlerts: () => remoteQuery(() => activeAlerts),
  acknowledgeExcursion: () => ({ updates: () => Promise.resolve() }),
  snoozeInstance: (arg: unknown) => {
    snoozes.calls.push(arg);
    return { updates: () => Promise.resolve() };
  },
  markSeen: (id: unknown) => {
    seenCalls.ids.push(id);
    return seenCalls.refused ? Promise.reject(new Error("Too many requests")) : Promise.resolve();
  },
}));

import AlertBanner from "./AlertBanner.svelte";

const firing: ActiveExcursionResponse = {
  id: "e",
  ruleName: "Low",
  startedAt: new Date().toISOString(),
  acknowledgesForEveryone: true,
};

describe("AlertBanner", () => {
  beforeEach(() => {
    seenCalls.ids = [];
    seenCalls.refused = false;
    snoozes.calls = [];
    activeAlerts = [];
  });

  it("tells a member who has seen the alarm", async () => {
    pageState.data = { hasAccount: true, effectivePermissions: ["alerts.readwrite"] };
    activeAlerts = [
      {
        ...firing,
        receipts: [
          { actorKind: AlertActorKind.PublicLink, seenAt: new Date().toISOString() },
          {
            actorKind: AlertActorKind.Guest,
            actorLabel: "Grandma",
            seenAt: new Date().toISOString(),
          },
        ],
      },
    ];

    await render(AlertBanner);

    await expect
      .element(page.getByText("Seen by Public link and Grandma (guest link)"))
      .toBeVisible();
    await expect.element(page.getByRole("button", { name: "Acknowledge" })).toBeVisible();
  });

  it("says when the snooze of an alert ends", async () => {
    await cdp().send("Emulation.setTimezoneOverride", { timezoneId: "UTC" });
    try {
      pageState.data = { hasAccount: true, effectivePermissions: ["alerts.readwrite"] };
      activeAlerts = [
        { ...firing, startedAt: "2026-04-28T03:15:00Z", snoozedUntil: "2026-04-28T04:45:00Z" },
      ];

      await render(AlertBanner);

      await expect.element(page.getByText(/Snoozed until 0?4:45/)).toBeVisible();
    } finally {
      await cdp().send("Emulation.setTimezoneOverride", { timezoneId: "" });
    }
  });

  it("labels the press Mute for me when the server says it mutes for the caller only", async () => {
    pageState.data = { hasAccount: true, effectivePermissions: ["alerts.readwrite"] };
    activeAlerts = [{ ...firing, acknowledgesForEveryone: false }];

    await render(AlertBanner);

    await expect.element(page.getByRole("button", { name: "Mute for me" })).toBeVisible();
    expect(page.getByRole("button", { name: "Acknowledge" }).elements()).toHaveLength(0);
  });

  it("labels the press Acknowledge when the server says so, whatever the page's permissions", async () => {
    pageState.data = { hasAccount: true, effectivePermissions: ["alerts.read"] };
    activeAlerts = [{ ...firing, acknowledgesForEveryone: true }];

    await render(AlertBanner);

    await expect.element(page.getByRole("button", { name: "Acknowledge" })).toBeVisible();
  });

  it("says an alert is held open while its data is missing, and why", async () => {
    pageState.data = { hasAccount: true, effectivePermissions: ["alerts.readwrite"] };
    const since = new Date(Date.now() - 2 * 60 * 60_000);
    activeAlerts = [
      {
        ...firing,
        hold: { since: since.toISOString(), facts: [{ fact: "glucose", reason: "absent" }] },
      },
    ];

    await render(AlertBanner);

    await expect
      .element(
        page.getByText(
          `Waiting for usable data since ${formatDateTimeCompact(since)}. This alert stays open while it has no usable data. It closes after 24 hours with no usable data.`
        )
      )
      .toBeVisible();
    await expect.element(page.getByText("Glucose readings: missing")).toBeVisible();
  });

  it("says nothing of a hold on an alert that is not held", async () => {
    pageState.data = { hasAccount: true, effectivePermissions: ["alerts.readwrite"] };
    activeAlerts = [firing];

    await render(AlertBanner);

    await expect.element(page.getByText("Low")).toBeVisible();
    expect(page.getByTestId("alert-hold").elements()).toHaveLength(0);
  });

  it("shows the age in one unit and the start time as its title", async () => {
    pageState.data = { hasAccount: true, effectivePermissions: ["alerts.readwrite"] };
    const startedAt = new Date(Date.now() - (3 * 60 + 5) * 60_000);
    activeAlerts = [{ ...firing, startedAt: startedAt.toISOString() }];

    await render(AlertBanner);

    const age = new Intl.RelativeTimeFormat("en", { style: "narrow", numeric: "auto" }).format(
      -3,
      "hour"
    );
    const shown = page.getByText(age, { exact: true });
    await expect.element(shown).toBeVisible();
    await expect.element(shown).toHaveAttribute("title", formatDateTimeCompact(startedAt));
  });

  it("labels a threshold alert by what it watches, not its condition type", async () => {
    pageState.data = { hasAccount: true, effectivePermissions: ["alerts.readwrite"] };
    activeAlerts = [{ ...firing, conditionType: AlertConditionType.Threshold }];

    await render(AlertBanner);

    await expect.element(page.getByText("Glucose threshold")).toBeVisible();
    expect(page.getByText("threshold", { exact: true }).elements()).toHaveLength(0);
  });

  it("labels a leaf alert with the rule builder's name for it", async () => {
    pageState.data = { hasAccount: true, effectivePermissions: ["alerts.readwrite"] };
    activeAlerts = [{ ...firing, conditionType: AlertConditionType.SignalLoss }];

    await render(AlertBanner);

    await expect.element(page.getByText("Signal loss")).toBeVisible();
  });

  it("offers a share or guest link only Seen", async () => {
    pageState.data = { hasAccount: false, effectivePermissions: ["alerts.read"] };
    activeAlerts = [firing];

    await render(AlertBanner);

    await page.getByRole("button", { name: "Seen" }).click();

    expect(seenCalls.ids).toEqual(["e"]);
    expect(page.getByRole("button", { name: "Mute for me" }).elements()).toHaveLength(0);
  });

  it("keeps an alarm up when the server did not take the Seen press", async () => {
    pageState.data = { hasAccount: false, effectivePermissions: ["alerts.read"] };
    activeAlerts = [{ ...firing, id: "refused" }];
    seenCalls.refused = true;

    await render(AlertBanner);
    await page.getByRole("button", { name: "Seen" }).click();

    await vi.waitFor(() => expect(seenCalls.ids).toEqual(["refused"]));
    await expect.element(page.getByRole("button", { name: "Seen" })).toBeEnabled();
    await expect.element(page.getByText("Low")).toBeVisible();
  });

  it.each([true, false])(
    "takes down only the alert that is answered, acknowledged for everyone: %s",
    async (acknowledgesForEveryone) => {
      pageState.data = { hasAccount: true, effectivePermissions: ["alerts.readwrite"] };
      activeAlerts = [
        { ...firing, id: "a", ruleName: "Overnight low", acknowledgesForEveryone },
        { ...firing, id: "b", ruleName: "Signal lost", acknowledgesForEveryone },
      ];

      await render(AlertBanner);
      const answer = acknowledgesForEveryone ? "Acknowledge" : "Mute for me";
      await page.getByRole("button", { name: answer }).first().click();

      await vi.waitFor(() =>
        expect(page.getByRole("button", { name: answer }).elements()).toHaveLength(1)
      );
      const left = ["Overnight low", "Signal lost"].filter(
        (name) => page.getByText(name).elements().length > 0
      );
      expect(left).toEqual(["Signal lost"]);
    }
  );

  it("leaves out an alarm a guest link has already seen", async () => {
    pageState.data = {
      hasAccount: false,
      isShareHost: false,
      effectivePermissions: ["alerts.read"],
    };
    activeAlerts = [
      { ...firing, id: "guest-seen", receipts: [{ seenAt: new Date().toISOString() }] },
    ];

    await render(AlertBanner);

    await expect.element(page.getByText("Low")).not.toBeInTheDocument();
  });

  it("keeps an alarm up on a public-link screen that another screen marked seen", async () => {
    pageState.data = {
      hasAccount: false,
      isShareHost: true,
      effectivePermissions: ["alerts.read"],
    };
    activeAlerts = [
      { ...firing, id: "other-screen", receipts: [{ seenAt: new Date().toISOString() }] },
    ];

    await render(AlertBanner);

    await expect.element(page.getByText("Low")).toBeVisible();
    await page.getByRole("button", { name: "Seen" }).click();
    await expect.element(page.getByText("Low")).not.toBeInTheDocument();
  });

  it("snoozes the excursion's instance, not the excursion", async () => {
    pageState.data = {
      hasAccount: true,
      effectivePermissions: ["alerts.readwrite", "alerts.acknowledge"],
    };
    activeAlerts = [{ ...firing, id: "exc-1", activeInstances: [{ id: "inst-1" }] }];

    await render(AlertBanner);
    await page.getByRole("button", { name: "Snooze for 15 minutes" }).click();

    expect(snoozes.calls).toEqual([{ instanceId: "inst-1", request: { minutes: 15 } }]);
  });

  it("offers no snooze without an active instance or the scope to snooze", async () => {
    pageState.data = {
      hasAccount: true,
      effectivePermissions: ["alerts.readwrite", "alerts.acknowledge"],
    };
    activeAlerts = [{ ...firing, activeInstances: [] }];
    const bare = await render(AlertBanner);
    await expect.element(page.getByText("Low")).toBeVisible();
    expect(page.getByRole("button", { name: /Snooze for/ }).elements()).toHaveLength(0);
    bare.unmount();

    pageState.data = { hasAccount: false, effectivePermissions: ["alerts.read"] };
    activeAlerts = [{ ...firing, id: "guest-no-snooze", activeInstances: [{ id: "i" }] }];
    await render(AlertBanner);
    await expect.element(page.getByRole("button", { name: "Seen" })).toBeVisible();
    expect(page.getByRole("button", { name: /Snooze for/ }).elements()).toHaveLength(0);
  });

  it("keeps a snoozed alert listed without offering another snooze", async () => {
    pageState.data = {
      hasAccount: true,
      effectivePermissions: ["alerts.readwrite", "alerts.acknowledge"],
    };
    activeAlerts = [
      {
        ...firing,
        activeInstances: [{ id: "i" }],
        snoozedUntil: new Date(Date.now() + 600_000).toISOString(),
      },
    ];

    await render(AlertBanner);

    await expect.element(page.getByText(/Snoozed until/)).toBeVisible();
    expect(page.getByRole("button", { name: /Snooze for/ }).elements()).toHaveLength(0);
  });

  it("keeps a silent alert listed and marks it", async () => {
    pageState.data = {
      hasAccount: true,
      effectivePermissions: ["alerts.readwrite", "alerts.acknowledge"],
    };
    activeAlerts = [
      { ...firing, activeInstances: [{ id: "i" }], silencedAt: new Date().toISOString() },
    ];

    await render(AlertBanner);

    await expect.element(page.getByTestId("alert-silent")).toBeVisible();
  });

  it.each([
    [{}, true],
    [{ snoozedUntil: new Date(Date.now() + 600_000).toISOString() }, false],
    [{ silencedAt: new Date().toISOString() }, false],
  ])(
    "says that Do Not Disturb holds an alert, unless it is quiet for another reason",
    async (quiet, says) => {
      pageState.data = { hasAccount: true, effectivePermissions: ["alerts.readwrite"] };
      activeAlerts = [
        { ...firing, activeInstances: [{ id: "i" }], heldByDoNotDisturb: true, ...quiet },
      ];

      await render(AlertBanner);

      await expect.element(page.getByText("Low")).toBeVisible();
      expect(page.getByText("Held by Do Not Disturb").elements()).toHaveLength(says ? 1 : 0);
    }
  );

  it("drops an alert once the server closes it", async () => {
    pageState.data = { hasAccount: true, effectivePermissions: ["alerts.readwrite"] };
    activeAlerts = [firing];

    await render(AlertBanner);
    await expect.element(page.getByText("Low")).toBeVisible();

    activeAlerts = [];
    flushSync();

    await expect.element(page.getByText("Low")).not.toBeInTheDocument();
  });
});
