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
  it("runs a served dismiss on the server, which archives it for any credential", async () => {
    const page = await runNotificationAction(
      api,
      notification(InAppNotificationType.ExternalApp),
      NotificationActionId.Dismiss
    );

    expect(page).toBeNull();
    expect(api.notifications.executeAction).toHaveBeenCalledWith(
      "n1",
      NotificationActionId.Dismiss
    );
  });

  it("archives an external notification after its link opens, and opens no other page", async () => {
    const page = await runNotificationAction(
      api,
      notification(InAppNotificationType.ExternalApp),
      NotificationActionId.Navigate,
      { rendersLinks: true }
    );

    expect(page).toBeNull();
    expect(api.notifications.dismissNotification).toHaveBeenCalledWith("n1");
    expect(api.notifications.executeAction).not.toHaveBeenCalled();
  });

  it("runs an action on an alert on the server", async () => {
    await runNotificationAction(
      api,
      notification(InAppNotificationType.AlertFiring),
      NotificationActionId.Ack
    );

    expect(api.notifications.executeAction).toHaveBeenCalledWith("n1", NotificationActionId.Ack);
  });

  it("runs a served action on any other type on the server, rather than opening the site", async () => {
    const page = await runNotificationAction(
      api,
      notification(InAppNotificationType.MealMatchingSuggestedMatch),
      NotificationActionId.Accept
    );

    expect(page).toBeNull();
    expect(api.notifications.executeAction).toHaveBeenCalledWith("n1", NotificationActionId.Accept);
  });

  it("opens the site's notifications page for an action that opens one of the app's dialogs", async () => {
    const page = await runNotificationAction(
      api,
      notification(InAppNotificationType.MealMatchingSuggestedMatch),
      NotificationActionId.Review
    );

    expect(page).toBe("https://ns.example.com/notifications");
    expect(api.notifications.executeAction).not.toHaveBeenCalled();
  });
});
