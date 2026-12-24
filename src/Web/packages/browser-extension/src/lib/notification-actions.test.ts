import { beforeEach, describe, expect, it, vi } from "vitest";
import {
  InAppNotificationType,
  NotificationActionId,
  NotificationDestination,
  NotificationUrgency,
  type InAppNotificationDto,
} from "@nocturne/api-client";
import { runNotificationAction } from "./notification-actions";
import { setServer } from "./sveltekit/app-paths";

const api = {
  notifications: {
    dismissNotification: vi.fn(() => Promise.resolve()),
    executeAction: vi.fn(() => Promise.resolve()),
    markAsRead: vi.fn(() => Promise.resolve()),
  },
};

function notification(
  type: InAppNotificationType,
  metadata?: Record<string, unknown>
): InAppNotificationDto {
  return {
    id: "n1",
    type,
    metadata,
    urgency: NotificationUrgency.Info,
    title: "Title",
    actions: [],
    shownInBell: true,
    raisedOnDevice: false,
  };
}

const openTab = vi.fn(({ url: _url }: { url: string }) => Promise.resolve());
vi.stubGlobal("chrome", { tabs: { create: openTab } });

beforeEach(() => {
  vi.clearAllMocks();
  setServer("https://ns.example.com");
});

describe("runNotificationAction", () => {
  const external = notification(InAppNotificationType.ExternalApp, {
    linkUrl: "https://app.example.com/plan",
  });
  const navigate = {
    actionId: NotificationActionId.Navigate,
    destination: NotificationDestination.ExternalLink,
  };

  it.each([
    [InAppNotificationType.ExternalApp, NotificationActionId.Dismiss],
    [InAppNotificationType.AlertFiring, NotificationActionId.Ack],
    [InAppNotificationType.MealMatchingSuggestedMatch, NotificationActionId.Accept],
  ])("runs a served action with no destination on the server: %s %s", async (type, actionId) => {
    await runNotificationAction(api, notification(type), { actionId });

    expect(openTab).not.toHaveBeenCalled();
    expect(api.notifications.executeAction).toHaveBeenCalledWith("n1", actionId);
  });

  it("archives an external notification, then opens its link", async () => {
    await runNotificationAction(api, external, navigate);

    expect(openTab).toHaveBeenCalledWith({ url: "https://app.example.com/plan" });
    expect(api.notifications.dismissNotification).toHaveBeenCalledWith("n1");
    expect(api.notifications.executeAction).not.toHaveBeenCalled();
  });

  it("opens the page only once the request is through, since a new tab closes the popup", async () => {
    let settle!: () => void;
    api.notifications.markAsRead.mockReturnValueOnce(
      new Promise<void>((resolve) => (settle = resolve))
    );
    const run = runNotificationAction(
      api,
      notification(InAppNotificationType.SystemInstanceKeyChanged),
      {
        actionId: NotificationActionId.OpenAlerts,
        destination: NotificationDestination.Alerts,
      }
    );

    await Promise.resolve();
    expect(openTab).not.toHaveBeenCalled();
    settle();
    await run;
    expect(openTab).toHaveBeenCalledWith({ url: "https://ns.example.com/alerts" });
  });

  it("opens the page, and still reports the failure, when the notification could not be archived", async () => {
    api.notifications.dismissNotification.mockRejectedValueOnce(new Error("gone"));

    await expect(runNotificationAction(api, external, navigate)).rejects.toThrow("gone");

    expect(openTab).toHaveBeenCalledWith({ url: "https://app.example.com/plan" });
  });

  it("opens a page of the linked site and marks the notification read", async () => {
    await runNotificationAction(
      api,
      notification(InAppNotificationType.GlucoseCompressionLowReview),
      {
        actionId: NotificationActionId.Review,
        destination: NotificationDestination.CompressionLows,
      }
    );

    expect(openTab).toHaveBeenCalledWith({
      url: "https://ns.example.com/reports/data-quality/compression-lows",
    });
    expect(api.notifications.markAsRead).toHaveBeenCalledWith("n1");
    expect(api.notifications.executeAction).not.toHaveBeenCalled();
  });

  it("opens the site's notifications page for an action that opens one of the app's dialogs", async () => {
    await runNotificationAction(
      api,
      notification(InAppNotificationType.MealMatchingSuggestedMatch),
      {
        actionId: NotificationActionId.Review,
        destination: NotificationDestination.MealMatchReview,
      }
    );

    expect(openTab).toHaveBeenCalledWith({ url: "https://ns.example.com/notifications" });
    expect(api.notifications.executeAction).not.toHaveBeenCalled();
    expect(api.notifications.markAsRead).not.toHaveBeenCalled();
  });
});
