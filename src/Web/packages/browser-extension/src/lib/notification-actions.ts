import type {
  InAppNotificationDto,
  NotificationActionDto,
  NotificationsClient,
} from "@nocturne/api-client";
import { notificationActionPlan } from "@nocturne/app/components/layout/notification-destinations.ts";
import { resolve } from "./sveltekit/app-paths";

/**
 * Runs an in-app notification's action the way the app does (`notificationActionPlan`) and opens
 * its page, if any. The app's dialogs live on its notifications page, so an action that opens one
 * there opens that page here.
 *
 * The page is opened after the request: a new tab closes the popup, which would drop a request
 * still waiting for its token. It opens as well when marking the notification read or archived
 * fails.
 */
export async function runNotificationAction(
  api: {
    notifications: Pick<
      NotificationsClient,
      "dismissNotification" | "executeAction" | "markAsRead"
    >;
  },
  notification: InAppNotificationDto,
  action: NotificationActionDto
): Promise<void> {
  const id = notification.id;
  if (!id || !action.actionId) return;

  const { opens, then } = notificationActionPlan(notification, action);
  const page = opens?.kind === "dialog" ? resolve("notifications") : opens?.href;
  try {
    if (then === "run") await api.notifications.executeAction(id, action.actionId);
    else if (then === "archive") await api.notifications.dismissNotification(id);
    else if (then === "read") await api.notifications.markAsRead(id);
  } finally {
    if (page) await openServerPage(page);
  }
}

/**
 * Opens a page in a new tab. Not in a tab already on that site: `tabs.query` ignores its `url`
 * filter for a site the extension has no access to, and a tab of the person's own site may hold
 * unsaved work.
 */
export async function openServerPage(url: string): Promise<void> {
  await chrome.tabs.create({ url });
}
