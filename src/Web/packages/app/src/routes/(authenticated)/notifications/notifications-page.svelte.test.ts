import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi, type MockInstance } from "vitest";
import { flushSync } from "svelte";
import {
  InAppNotificationType,
  NotificationDestination,
  NotificationUrgency,
  type InAppNotificationDto,
} from "@nocturne/api-client";
import type { RealtimeStore } from "#lib/stores/realtime-store.svelte.js";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { setListRead } from "#lib/test-stubs/test-realtime-store.js";

const server = vi.hoisted(() => ({
  executed: [] as string[],
  refresh: undefined as MockInstance | undefined,
}));

vi.mock("#lib/api/generated/notifications.generated.remote.js", () => ({
  executeAction: ({ actionId }: { actionId: string }) => {
    server.executed.push(actionId);
    return Promise.resolve();
  },
  dismissNotification: () => Promise.resolve(),
  markAsRead: () => Promise.resolve(),
  markAllAsRead: () => Promise.resolve(),
}));

vi.mock("#lib/api/generated/trackers.generated.remote.js", () => ({
  getInstanceHistory: () => {
    const query = remoteQuery(() => []);
    server.refresh = vi.spyOn(query, "refresh");
    return query;
  },
}));

import Harness from "#lib/stores/RealtimePageHarness.test.svelte";
import NotificationsPage from "./+page.svelte";

const now = new Date().toISOString();
const infoNotice: InAppNotificationDto = {
  id: "n1",
  type: "system.notice",
  urgency: NotificationUrgency.Info,
  title: "Release notes ready",
  createdAt: now,
  shownInBell: true,
  raisedOnDevice: false,
  actions: [{ actionId: "dismiss", label: "Dismiss" }],
};
const urgentNotice: InAppNotificationDto = {
  id: "n2",
  type: "tracker.due",
  urgency: NotificationUrgency.Urgent,
  title: "Pump battery low",
  createdAt: now,
  shownInBell: true,
  raisedOnDevice: false,
};

async function show(setup: (store: RealtimeStore) => void, canViewRealtimeData = true) {
  return render(Harness, {
    Page: NotificationsPage,
    onstore: (store: RealtimeStore) => {
      store.inAppNotifications = [];
      store.trackerInstances = [];
      store.trackerHistoryRevision = 0;
      store.readsLiveData = () => canViewRealtimeData;
      store.isReady = true;
      setListRead(store, "notifications", "loaded");
      setListRead(store, "trackers", "loaded");
      setup(store);
    },
  });
}

describe("notifications page", () => {
  beforeEach(() => {
    server.executed = [];
  });

  it("lists every in-app notification, most urgent first, above the tracker section", async () => {
    await show((store) => {
      store.inAppNotifications = [infoNotice, urgentNotice];
    });

    await expect.element(page.getByText("Pump battery low")).toBeVisible();
    await expect.element(page.getByText("Release notes ready")).toBeVisible();
    const text = document.body.innerText;
    expect(text.indexOf("Pump battery low")).toBeLessThan(text.indexOf("Release notes ready"));
    expect(text.indexOf("Release notes ready")).toBeLessThan(text.indexOf("Tracker alerts"));
    expect(page.getByText("No active notifications or tracker alerts").elements()).toHaveLength(0);
  });

  it("lists a notification that is turned off in the bell", async () => {
    await show((store) => {
      store.inAppNotifications = [{ ...infoNotice, shownInBell: false }];
    });

    await expect.element(page.getByText("Release notes ready")).toBeVisible();
    expect(page.getByText("No active notifications or tracker alerts").elements()).toHaveLength(0);
  });

  it("runs a notification's action as the bell does", async () => {
    await show((store) => {
      store.inAppNotifications = [infoNotice];
    });

    await page.getByRole("button", { name: "Dismiss" }).click();

    await expect.poll(() => server.executed).toEqual(["dismiss"]);
    await vi.waitFor(() =>
      expect(page.getByText("Release notes ready").elements()).toHaveLength(0)
    );
  });

  it("opens the meal match review dialog from the page", async () => {
    await show((store) => {
      store.inAppNotifications = [
        {
          id: "n3",
          type: InAppNotificationType.MealMatchingSuggestedMatch,
          urgency: NotificationUrgency.Info,
          title: "Meal match found",
          createdAt: now,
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
      ];
    });

    const dialog = page.getByRole("dialog");
    expect(dialog.elements()).toHaveLength(0);

    await page.getByRole("button", { name: "Review", exact: true }).click();

    await expect.element(dialog).toBeVisible();
    await expect.element(dialog.getByText("When did you eat this, and how much?")).toBeVisible();
  });

  it("shows the page empty state only when both sections are empty", async () => {
    await show(() => {});
    await expect.element(page.getByText("No active notifications or tracker alerts")).toBeVisible();
    expect(page.getByText("No active notifications", { exact: true }).elements()).toHaveLength(0);
    expect(page.getByText("No active tracker alerts").elements()).toHaveLength(0);
  });

  it("says the tracker alerts are not available, not that there are none, when they are withheld", async () => {
    await show((store) => setListRead(store, "trackers", "refused"));

    await expect
      .element(page.getByText("Not available with your access: Tracker alerts"))
      .toBeVisible();
    expect(page.getByText("No active notifications or tracker alerts").elements()).toHaveLength(0);
  });

  it("keeps the page empty state off when only the trackers section is empty", async () => {
    await show((store) => {
      store.inAppNotifications = [infoNotice];
    });

    await expect.element(page.getByText("Release notes ready")).toBeVisible();
    await expect.element(page.getByText("No active tracker alerts")).toBeVisible();
    expect(page.getByText("No active notifications or tracker alerts").elements()).toHaveLength(0);
  });

  describe("when a first read failed", () => {
    const empty = () => page.getByText("No active notifications or tracker alerts");

    it("shows the error, not the empty state, when both lists failed", async () => {
      await show((store) => {
        setListRead(store, "notifications", "failed");
        setListRead(store, "trackers", "failed");
      });

      await expect
        .element(
          page.getByText(
            "Could not load the notifications and tracker alerts. Reload the page to try again."
          )
        )
        .toBeVisible();
      expect(empty().elements()).toHaveLength(0);
    });

    it.each([
      ["notifications", "Could not load the notifications. Reload the page to try again."],
      ["trackers", "Could not load the tracker alerts. Reload the page to try again."],
    ] as const)("names the %s list when only it failed", async (list, message) => {
      await show((store) => setListRead(store, list, "failed"));

      await expect.element(page.getByText(message)).toBeVisible();
      expect(empty().elements()).toHaveLength(0);
    });

    it("shows the error in the section of the list that failed beside the other's rows", async () => {
      await show((store) => {
        store.inAppNotifications = [infoNotice];
        setListRead(store, "trackers", "failed");
      });

      await expect.element(page.getByText("Release notes ready")).toBeVisible();
      await expect
        .element(page.getByText("Could not load the tracker alerts. Reload the page to try again."))
        .toBeVisible();
      expect(page.getByText("No active tracker alerts").elements()).toHaveLength(0);
    });

    it("clears the error once the list loads", async () => {
      let store!: RealtimeStore;
      await show((s) => {
        store = s;
        setListRead(s, "notifications", "failed");
      });
      await expect
        .element(page.getByText("Could not load the notifications. Reload the page to try again."))
        .toBeVisible();

      setListRead(store, "notifications", "loaded");
      flushSync();

      await expect.element(empty()).toBeVisible();
      expect(
        page.getByText("Could not load the notifications. Reload the page to try again.").elements()
      ).toHaveLength(0);
    });
  });

  it("re-reads the history when a tracker completes", async () => {
    let store!: RealtimeStore;
    await show((s) => {
      store = s;
    });
    await expect.element(page.getByText("No history yet")).toBeVisible();
    expect(server.refresh).not.toHaveBeenCalled();

    store.trackerHistoryRevision++;
    flushSync();

    await vi.waitFor(() => expect(server.refresh).toHaveBeenCalledOnce());
  });

  describe("before the realtime store has its data", () => {
    const empty = () => page.getByText("No active notifications or tracker alerts");

    it("shows a placeholder, never the empty state", async () => {
      await show((store) => {
        store.isReady = false;
      });

      await expect.element(page.getByTestId("notifications-loading")).toBeVisible();
      expect(empty().elements()).toHaveLength(0);
    });

    it("lists the notifications the store then receives, with no empty state in between", async () => {
      let store!: RealtimeStore;
      await show((s) => {
        store = s;
        s.isReady = false;
      });
      await expect.element(page.getByTestId("notifications-loading")).toBeVisible();

      store.inAppNotifications = [infoNotice];
      store.isReady = true;
      flushSync();

      await expect.element(page.getByText("Release notes ready")).toBeVisible();
      expect(page.getByTestId("notifications-loading").elements()).toHaveLength(0);
      expect(empty().elements()).toHaveLength(0);
    });

    it("shows the empty state when the store will never load for this member", async () => {
      await show((store) => {
        store.isReady = false;
      }, false);

      await expect.element(empty()).toBeVisible();
      expect(page.getByTestId("notifications-loading").elements()).toHaveLength(0);
    });

    it("shows the empty state once the store has loaded with nothing", async () => {
      let store!: RealtimeStore;
      await show((s) => {
        store = s;
        s.isReady = false;
      });

      store.isReady = true;
      flushSync();

      await expect.element(empty()).toBeVisible();
      expect(page.getByTestId("notifications-loading").elements()).toHaveLength(0);
    });
  });
});
