import { beforeEach, describe, expect, it, vi } from "vitest";
import {
  InAppNotificationType,
  NotificationActionId,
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

function notification(type: InAppNotificationType): InAppNotificationDto {
  return {
    id: "n1",
    type,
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
  it("archives a dismissed notification through the endpoint that needs no scope", async () => {
    const page = await runNotificationAction(api, notification(InAppNotificationType.ExternalApp), NotificationActionId.Dismiss);

    expect(page).toBeNull();
    expect(api.notifications.dismissNotification).toHaveBeenCalledWith("n1");
    expect(api.notifications.executeAction).not.toHaveBeenCalled();
  });

  it("archives an external notification after its link opens, and opens no other page", async () => {
    const page = await runNotificationAction(
      api,
      notification(InAppNotificationType.ExternalApp),
      NotificationActionId.Navigate,
      { rendersLinks: true },
    );

    expect(page).toBeNull();
    expect(api.notifications.dismissNotification).toHaveBeenCalledWith("n1");
    expect(api.notifications.executeAction).not.toHaveBeenCalled();
  });

  it("runs an action on an alert, which device.notify allows", async () => {
    await runNotificationAction(api, notification(InAppNotificationType.AlertFiring), NotificationActionId.Ack);

    expect(api.notifications.executeAction).toHaveBeenCalledWith("n1", NotificationActionId.Ack);
  });

  it("opens the site's notifications page for an action the credential cannot run", async () => {
    const page = await runNotificationAction(
      api,
      notification(InAppNotificationType.MealMatchingSuggestedMatch),
      NotificationActionId.Accept,
    );

    expect(page).toBe("https://ns.example.com/notifications");
    expect(api.notifications.executeAction).not.toHaveBeenCalled();
  });
});
