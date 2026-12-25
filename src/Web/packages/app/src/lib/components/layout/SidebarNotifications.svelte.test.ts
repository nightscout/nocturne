import { render } from "vitest-browser-svelte";
import type { ComponentProps } from "svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, onTestFinished, vi } from "vitest";
import { toast } from "svelte-sonner";
import { missingScopeError } from "#lib/forms/submit-messages.svelte.js";
import {
  InAppNotificationType,
  NotificationActionId,
  NotificationDestination,
  NotificationLabel,
  NotificationUrgency,
  type InAppNotificationDto,
} from "@nocturne/api-client";

const server = vi.hoisted(() => ({
  answer: (): Promise<unknown> => Promise.resolve(),
  executed: [] as string[],
  read: [] as string[],
  dismissed: [] as string[],
  markedAll: 0,
}));

vi.mock("#lib/api/generated/notifications.generated.remote.js", () => ({
  executeAction: ({ actionId }: { actionId: string }) => {
    server.executed.push(actionId);
    return server.answer();
  },
  dismissNotification: (id: string) => {
    server.dismissed.push(id);
    return server.answer();
  },
  markAsRead: (id: string) => {
    server.read.push(id);
    return server.answer();
  },
  markAllAsRead: () => {
    server.markedAll += 1;
    return server.answer();
  },
}));

import { TAKEOVER_SESSION_KEY } from "#lib/takeovers/takeover-queue.svelte.js";
import type { RealtimeStore } from "#lib/stores/realtime-store.svelte.js";
import { awaitFirstReads } from "#lib/test-stubs/test-realtime-store.js";
import Harness from "./SidebarNotificationsHarness.test.svelte";

const changeSite: InAppNotificationDto = {
  id: "n2",
  type: "tracker.due",
  urgency: NotificationUrgency.Warn,
  title: "Change site",
  createdAt: new Date().toISOString(),
  shownInBell: true,
  raisedOnDevice: false,
  actions: [{ actionId: "dismiss", label: "Dismiss" }],
};

/** A server answer the test settles by hand. */
function pending() {
  let settle!: { resolve: () => void; reject: (err: unknown) => void };
  const answer = new Promise<void>((resolve, reject) => {
    settle = { resolve, reject };
  });
  server.answer = () => answer;
  return settle;
}

/** Keeps the page while a test follows a link. */
function stayOnPage() {
  const stay = (e: Event) => e.preventDefault();
  document.addEventListener("click", stay);
  onTestFinished(() => document.removeEventListener("click", stay));
}

describe("SidebarNotifications", () => {
  beforeEach(() => {
    vi.restoreAllMocks();
    server.answer = () => Promise.resolve();
    server.executed = [];
    server.read = [];
    server.dismissed = [];
    server.markedAll = 0;
  });

  it("shows the empty state only once the first read lands with no notification", async () => {
    let store!: RealtimeStore;
    await render(Harness, {
      notifications: [],
      observe: (s) => {
        store = s;
        awaitFirstReads(s);
      },
    });
    await page.getByRole("button", { name: "Notifications" }).click();

    await expect.element(page.getByRole("status", { name: "Loading" })).toBeVisible();
    expect(page.getByText("No active notifications").elements()).toHaveLength(0);

    store.isReady = true;

    await expect.element(page.getByText("No active notifications")).toBeVisible();
    expect(page.getByRole("status", { name: "Loading" }).elements()).toHaveLength(0);
  });

  it("opens the notification settings from Manage when the bell lists notifications", async () => {
    await render(Harness, { notifications: [changeSite] });

    await page.getByRole("button", { name: "Notifications" }).click();

    await expect.element(page.getByText("Change site")).toBeVisible();
    await expect
      .element(page.getByRole("link", { name: "Manage", exact: true }))
      .toHaveAttribute("href", "/settings/notifications");
  });

  it("opens the notifications page from the empty-state action, and still offers Manage", async () => {
    await render(Harness, { notifications: [] });

    await page.getByRole("button", { name: "Notifications" }).click();

    await expect.element(page.getByText("No active notifications")).toBeVisible();
    await expect
      .element(page.getByRole("link", { name: "View notifications", exact: true }))
      .toHaveAttribute("href", "/notifications");
    await expect
      .element(page.getByRole("link", { name: "Manage", exact: true }))
      .toHaveAttribute("href", "/settings/notifications");
  });

  it("shows an error, not the empty state, when the first read of the notifications failed", async () => {
    await render(Harness, { notifications: [], failed: true });

    await page.getByRole("button", { name: "Notifications" }).click();

    await expect
      .element(page.getByText("Could not load the notifications. Reload the page to try again."))
      .toBeVisible();
    expect(page.getByText("No active notifications").elements()).toHaveLength(0);
  });

  it("says that the notifications it lists may not be all when their read failed", async () => {
    await render(Harness, { notifications: [changeSite], failed: true });

    await page.getByRole("button", { name: "Notifications" }).click();

    await expect.element(page.getByText("Change site")).toBeVisible();
    await expect.element(page.getByText("Could not load all data.")).toBeVisible();
  });

  it("shows the empty state when the notifications loaded with none", async () => {
    await render(Harness, { notifications: [] });

    await page.getByRole("button", { name: "Notifications" }).click();

    await expect.element(page.getByText("No active notifications")).toBeVisible();
    expect(
      page.getByText("Could not load the notifications. Reload the page to try again.").elements()
    ).toHaveLength(0);
  });

  it("marks an alert channel notice read when its link is followed, and runs no server action", async () => {
    await render(Harness, {
      notifications: [
        {
          id: "ch1",
          type: InAppNotificationType.AlertChannelNotSending,
          urgency: NotificationUrgency.Warn,
          title: NotificationLabel.AlertChannelStopped,
          createdAt: new Date().toISOString(),
          shownInBell: true,
          raisedOnDevice: false,
          metadata: { alertRuleId: "rule-7", state: "stopped", channelType: "webhook" },
          actions: [
            {
              actionId: NotificationActionId.OpenRule,
              label: NotificationLabel.EditAlert,
              destination: NotificationDestination.AlertRule,
            },
          ],
        },
      ],
    });

    stayOnPage();

    await page.getByRole("button", { name: "Notifications" }).click();
    await page.getByRole("link", { name: "Edit this alert" }).click();

    await expect.poll(() => server.read).toEqual(["ch1"]);
    expect(server.executed).toEqual([]);
  });

  it.each([InAppNotificationType.TeamStaffWaiting, InAppNotificationType.TeamStaffJoined])(
    "marks a %s notice read when its link is followed, and runs no server action",
    async (type) => {
      await render(Harness, {
        notifications: [
          {
            id: "ts1",
            type,
            urgency: NotificationUrgency.Info,
            title:
              type === InAppNotificationType.TeamStaffWaiting
                ? NotificationLabel.TeamStaffWaiting
                : NotificationLabel.TeamStaffJoined,
            createdAt: new Date().toISOString(),
            shownInBell: true,
            raisedOnDevice: false,
            metadata: { team: "Ward 4", teamId: "0199a1b2-0000-7000-8000-0000000000bb", count: 2 },
            actions: [
              {
                actionId: NotificationActionId.OpenTeam,
                label: NotificationLabel.OpenTeam,
                destination: NotificationDestination.Team,
              },
            ],
          },
        ],
      });

      stayOnPage();

      await page.getByRole("button", { name: "Notifications" }).click();
      await page.getByRole("link", { name: "Open the team" }).click();

      await expect.poll(() => server.read).toEqual(["ts1"]);
      expect(server.executed).toEqual([]);
    }
  );

  it("lists what to enter again after an instance key change and opens the alerts", async () => {
    await render(Harness, {
      notifications: [
        {
          id: "k1",
          type: InAppNotificationType.SystemInstanceKeyChanged,
          urgency: NotificationUrgency.Urgent,
          title: NotificationLabel.InstanceKeyChanged,
          createdAt: new Date().toISOString(),
          shownInBell: true,
          raisedOnDevice: false,
          metadata: {
            Connectors: ["Dexcom", "Glooko"],
            AlertChannels: [
              { ruleName: "High glucose", destination: "hooks.example.com" },
              { ruleName: "Low glucose", destination: "" },
            ],
          },
          actions: [
            {
              actionId: NotificationActionId.OpenConnectors,
              label: NotificationLabel.OpenConnectors,
              destination: NotificationDestination.Connectors,
            },
            {
              actionId: NotificationActionId.OpenAlerts,
              label: NotificationLabel.OpenAlerts,
              destination: NotificationDestination.Alerts,
            },
          ],
        },
      ],
    });

    await page.getByRole("button", { name: "Notifications" }).click();

    await expect.element(page.getByText("Enter some secrets again")).toBeVisible();
    await expect
      .element(page.getByTestId("instance-key-connectors"))
      .toMatchTextContent("Connectors: Dexcom and Glooko");
    await expect
      .element(page.getByTestId("instance-key-alert-channels"))
      .toMatchTextContent("Alert webhooks: High glucose (hooks.example.com) and Low glucose");

    stayOnPage();
    const alerts = page.getByRole("link", { name: "Open alerts", exact: true });
    await expect.element(alerts).toHaveAttribute("href", "/alerts");
    await alerts.click();

    await expect.poll(() => server.read).toEqual(["k1"]);
    expect(server.executed).toEqual([]);
  });

  it("names the platform credentials to enter again and opens the platform settings", async () => {
    await render(Harness, {
      notifications: [
        {
          id: "k2",
          type: InAppNotificationType.SystemInstanceKeyChangedPlatform,
          urgency: NotificationUrgency.Warn,
          title: NotificationLabel.InstanceKeyChangedPlatform,
          createdAt: new Date().toISOString(),
          shownInBell: true,
          raisedOnDevice: false,
          metadata: { PlatformSettings: ["discord", "resend"] },
          actions: [
            {
              actionId: NotificationActionId.OpenPlatformSettings,
              label: NotificationLabel.OpenPlatformSettings,
              destination: NotificationDestination.PlatformSettings,
            },
          ],
        },
      ],
    });

    await page.getByRole("button", { name: "Notifications" }).click();

    await expect
      .element(
        page.getByText("Nocturne cannot read the saved credentials for Discord and Resend (email).")
      )
      .toBeVisible();
    await expect
      .element(page.getByRole("link", { name: "Open platform settings", exact: true }))
      .toHaveAttribute("href", "/settings/admin?tab=integrations");
  });

  it.each([
    {
      type: InAppNotificationType.ExternalApp,
      metadata: { senderName: "Sugarmate", linkUrl: "https://app.example.com/plan" },
      action: {
        actionId: NotificationActionId.Navigate,
        label: "Open the link",
        destination: NotificationDestination.ExternalLink,
      },
    },
    {
      type: InAppNotificationType.ApiKeyRotation,
      metadata: {},
      action: {
        actionId: NotificationActionId.ManageKeys,
        label: "Open the link",
        destination: NotificationDestination.ApiKeys,
      },
    },
  ])(
    "archives a $type notice after its link opens without asking the server to run it",
    async ({ type, metadata, action }) => {
      await render(Harness, {
        notifications: [{ ...changeSite, id: "x1", type, metadata, actions: [action] }],
      });

      stayOnPage();
      await page.getByRole("button", { name: "Notifications" }).click();
      await page.getByRole("link", { name: "Open the link" }).click();

      await expect.poll(() => server.dismissed).toEqual(["x1"]);
      expect(server.executed).toEqual([]);
    }
  );

  it("loads the meal match review dialog when a suggested match is first reviewed", async () => {
    await render(Harness, {
      notifications: [
        {
          id: "n1",
          type: InAppNotificationType.MealMatchingSuggestedMatch,
          urgency: NotificationUrgency.Info,
          title: "Meal match found",
          createdAt: new Date().toISOString(),
          shownInBell: true,
          raisedOnDevice: false,
          sourceId: "food-1",
          metadata: { carbIntakeId: "carb-1", foodEntryCarbs: 40 },
          actions: [
            {
              actionId: "review",
              label: "Review",
              destination: NotificationDestination.MealMatchReview,
            },
          ],
        },
      ],
    });

    const dialog = page.getByRole("dialog");
    expect(dialog.elements()).toHaveLength(0);

    await page.getByRole("button", { name: "Notifications" }).click();
    await page.getByRole("button", { name: "Review", exact: true }).click();

    await expect.element(dialog).toBeVisible();
    await expect.element(dialog.getByText("When did you eat this, and how much?")).toBeVisible();
  });

  it("takes an acted-on notification off the tray before the server answers", async () => {
    const answer = pending();
    await render(Harness, { notifications: [changeSite] });

    const bell = page.getByRole("button", { name: "Notifications" });
    await bell.click();
    await page.getByRole("button", { name: "Dismiss", exact: true }).click();
    await bell.click();

    await expect.element(page.getByText("No active notifications")).toBeVisible();
    expect(page.getByText("Change site").elements()).toHaveLength(0);
    answer.resolve();
  });

  it("puts the notification back and says so when the action fails", async () => {
    const error = vi.spyOn(toast, "error");
    const answer = pending();
    await render(Harness, { notifications: [changeSite] });

    const bell = page.getByRole("button", { name: "Notifications" });
    await bell.click();
    await page.getByRole("button", { name: "Dismiss", exact: true }).click();
    await bell.click();
    await expect.element(page.getByText("No active notifications")).toBeVisible();

    answer.reject(Object.assign(new Error("boom"), { status: 500 }));

    await expect.element(page.getByText("Change site")).toBeVisible();
    expect(error).toHaveBeenCalledOnce();
  });

  it("keeps the notification and names the missing scope when the server refuses the action for it", async () => {
    const error = vi.spyOn(toast, "error");
    const answer = pending();
    await render(Harness, { notifications: [changeSite] });

    const bell = page.getByRole("button", { name: "Notifications" });
    await bell.click();
    await page.getByRole("button", { name: "Dismiss", exact: true }).click();
    await bell.click();
    await expect.element(page.getByText("No active notifications")).toBeVisible();

    answer.reject({
      status: 403,
      body: {
        message: "This operation requires the 'treatments.readwrite' scope.",
        code: "missing_scope",
      },
    });

    await expect.element(page.getByText("Change site")).toBeVisible();
    expect(error).toHaveBeenCalledExactlyOnceWith(missingScopeError());
  });

  it("leaves a notification off the tray when the server says it is gone", async () => {
    const error = vi.spyOn(toast, "error");
    const answer = pending();
    await render(Harness, { notifications: [changeSite] });

    const bell = page.getByRole("button", { name: "Notifications" });
    await bell.click();
    await page.getByRole("button", { name: "Dismiss", exact: true }).click();
    await bell.click();
    await expect.element(page.getByText("No active notifications")).toBeVisible();

    answer.reject(Object.assign(new Error("Not found"), { status: 404 }));

    await vi.waitFor(() => expect(error).toHaveBeenCalledOnce());
    expect(page.getByText("Change site").elements()).toHaveLength(0);
  });

  it("leaves a notification its member turned off out of the bell and its count", async () => {
    await render(Harness, {
      notifications: [
        changeSite,
        {
          id: "n3",
          type: InAppNotificationType.MembershipApproved,
          urgency: NotificationUrgency.Urgent,
          title: "Access approved",
          createdAt: new Date().toISOString(),
          shownInBell: false,
          raisedOnDevice: false,
        },
      ],
    });

    const bell = page.getByRole("button", { name: "Notifications" });
    await expect.element(bell.getByText("1")).toBeVisible();
    expect(bell.getByText("2").elements()).toHaveLength(0);
    await bell.click();

    await expect.element(page.getByText("Change site")).toBeVisible();
    expect(page.getByText("Access approved").elements()).toHaveLength(0);
  });

  it("says where the notifications are when every one is hidden from the bell", async () => {
    await render(Harness, { notifications: [{ ...changeSite, shownInBell: false }] });

    const bell = page.getByRole("button", { name: "Notifications" });
    expect(bell.getByText("1").elements()).toHaveLength(0);
    await bell.click();

    await expect
      .element(page.getByText("Notifications you hid from the bell are on the notifications page."))
      .toBeVisible();
    expect(page.getByText("No active notifications").elements()).toHaveLength(0);
    expect(page.getByText("Change site").elements()).toHaveLength(0);
    await expect
      .element(page.getByRole("link", { name: "View notifications", exact: true }))
      .toHaveAttribute("href", "/notifications");
    await expect
      .element(page.getByRole("link", { name: "Manage", exact: true }))
      .toHaveAttribute("href", "/settings/notifications");
  });

  it("marks the notifications the bell shows read at once, leaves the hidden ones unread, and restores the badge when that fails", async () => {
    const answer = pending();
    let store!: Parameters<NonNullable<ComponentProps<typeof Harness>["observe"]>>[0];
    await render(Harness, {
      notifications: [changeSite, { ...changeSite, id: "hidden", shownInBell: false }],
      observe: (s) => (store = s),
    });

    const bell = page.getByRole("button", { name: "Notifications" });
    await expect.element(bell.getByText("1")).toBeVisible();
    await bell.click();
    await page.getByRole("button", { name: "Mark all read" }).click();

    expect(store.inAppNotifications.map((n) => [n.id, Boolean(n.readAt)])).toEqual([
      ["n2", true],
      ["hidden", false],
    ]);

    await expect.element(page.getByText("Change site")).toBeVisible();
    expect(server.markedAll).toBe(1);
    expect(bell.getByText("1").elements()).toHaveLength(0);

    answer.reject(new Error("offline"));

    await expect.element(bell.getByText("1")).toBeVisible();
  });

  it("lists a deferred announcement under To see, counts it on the badge, and opens or dismisses it there", async () => {
    sessionStorage.setItem(TAKEOVER_SESSION_KEY, "coach");
    onTestFinished(() => sessionStorage.clear());
    const open = vi.fn();
    const dismiss = vi.fn();
    await render(Harness, { notifications: [changeSite], waiting: { open, dismiss } });

    const bell = page.getByRole("button", { name: "Notifications" });
    await expect.element(bell).toMatchTextContent("2");
    await bell.click();
    const toSee = page.getByRole("region", { name: "To see" });
    await expect.element(toSee.getByText("Your year in review is ready")).toBeVisible();
    await expect.element(page.getByText("Change site")).toBeVisible();

    await toSee.getByRole("button", { name: "Open" }).click();
    expect(open).toHaveBeenCalledOnce();

    await bell.click();
    await toSee.getByRole("button", { name: "Dismiss" }).click();
    expect(dismiss).toHaveBeenCalledOnce();
    await expect.element(toSee).not.toBeInTheDocument();
    await expect.element(bell).toMatchTextContent("1");
  });

  it.each([
    [[NotificationUrgency.Info, NotificationUrgency.Warn], "bg-severity-warn"],
    [[NotificationUrgency.Warn, NotificationUrgency.Hazard], "bg-severity-hazard"],
    [
      [NotificationUrgency.Hazard, NotificationUrgency.Urgent, NotificationUrgency.Info],
      "bg-severity-urgent",
    ],
  ])("colours the badge by the highest unread urgency %j", async (levels, colour) => {
    await render(Harness, {
      notifications: levels.map((urgency, n) => ({
        ...changeSite,
        id: `u${n}`,
        urgency,
      })),
    });

    const badge = page
      .getByRole("button", { name: "Notifications" })
      .getByText(String(levels.length));
    await expect.element(badge).toBeVisible();
    expect(badge.element().className).toContain(colour);
  });
});
