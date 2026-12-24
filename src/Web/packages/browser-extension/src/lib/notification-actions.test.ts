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

function notification(type: InAppNotificationType, metadata?: Record<string, unknown>): InAppNotificationDto {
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

beforeEach(() => {
  vi.clearAllMocks();
  setServer("https://ns.example.com");
});

describe("runNotificationAction", () => {
  const external = notification(InAppNotificationType.ExternalApp, { linkUrl: "https://app.example.com/plan" });
  const navigate = {
    actionId: NotificationActionId.Navigate,
    destination: NotificationDestination.ExternalLink,
  };

  it.each([
    [InAppNotificationType.ExternalApp, NotificationActionId.Dismiss],
    [InAppNotificationType.AlertFiring, NotificationActionId.Ack],
    [InAppNotificationType.MealMatchingSuggestedMatch, NotificationActionId.Accept],
  ])("runs a served action with no destination on the server: %s %s", async (type, actionId) => {
    const page = await runNotificationAction(api, notification(type), { actionId });

    expect(page).toBeNull();
    expect(api.notifications.executeAction).toHaveBeenCalledWith("n1", actionId);
  });

  it("archives an external notification, then opens its link", async () => {
    expect(await runNotificationAction(api, external, navigate)).toBe("https://app.example.com/plan");
    expect(api.notifications.dismissNotification).toHaveBeenCalledWith("n1");
    expect(api.notifications.executeAction).not.toHaveBeenCalled();
  });

  it("answers with the page only once the request is through, since opening it closes the popup", async () => {
    let settle!: () => void;
    api.notifications.markAsRead.mockReturnValueOnce(new Promise<void>((resolve) => (settle = resolve)));
    let page: string | null | undefined;
    const run = runNotificationAction(api, notification(InAppNotificationType.SystemInstanceKeyChanged), {
      actionId: NotificationActionId.OpenAlerts,
      destination: NotificationDestination.Alerts,
    }).then((opened) => (page = opened));

    await Promise.resolve();
    expect(page).toBeUndefined();
    settle();
    await run;
    expect(page).toBe("https://ns.example.com/alerts");
  });

  it("opens a page of the linked site and marks the notification read", async () => {
    const page = await runNotificationAction(api, notification(InAppNotificationType.GlucoseCompressionLowReview), {
      actionId: NotificationActionId.Review,
      destination: NotificationDestination.CompressionLows,
    });

    expect(page).toBe("https://ns.example.com/reports/data-quality/compression-lows");
    expect(api.notifications.markAsRead).toHaveBeenCalledWith("n1");
    expect(api.notifications.executeAction).not.toHaveBeenCalled();
  });

  it("opens the site's notifications page for an action that opens one of the app's dialogs", async () => {
    const page = await runNotificationAction(
      api,
      notification(InAppNotificationType.MealMatchingSuggestedMatch),
      { actionId: NotificationActionId.Review, destination: NotificationDestination.MealMatchReview },
    );

    expect(page).toBe("https://ns.example.com/notifications");
    expect(api.notifications.executeAction).not.toHaveBeenCalled();
    expect(api.notifications.markAsRead).not.toHaveBeenCalled();
  });
});
