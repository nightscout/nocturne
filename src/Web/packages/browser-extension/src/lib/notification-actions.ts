import type {
  InAppNotificationDto,
  NotificationActionDto,
  NotificationsClient,
} from "@nocturne/api-client";
import { notificationActionPlan } from "@nocturne/app/components/layout/notification-destinations.ts";
import { resolve } from "./sveltekit/app-paths";

/**
 * Runs an in-app notification's action the way the app does (`notificationActionPlan`) and answers
 * with the page to open, if any. The app's dialogs live on its notifications page, so an action that
 * opens one there opens that page here.
 *
 * `rendersLinks` is true where `NotificationItem` draws the action, whose button is itself the link to
 * the page.
 */
export async function runNotificationAction(
  api: { notifications: Pick<NotificationsClient, "dismissNotification" | "executeAction" | "markAsRead"> },
  notification: InAppNotificationDto,
  action: NotificationActionDto,
  { rendersLinks = false }: { rendersLinks?: boolean } = {},
): Promise<string | null> {
  const id = notification.id;
  if (!id || !action.actionId) return null;

  const { opens, then } = notificationActionPlan(notification, action);
  if (then === "run") await api.notifications.executeAction(id, action.actionId);
  else if (then === "archive") await api.notifications.dismissNotification(id);
  else if (then === "read") await api.notifications.markAsRead(id);

  if (opens?.kind === "dialog") return resolve("notifications");
  return rendersLinks ? null : (opens?.href ?? null);
}

/**
 * Opens a page in a new tab. Not in a tab already on that site: `tabs.query` ignores its `url`
 * filter for a site the extension has no access to, and a tab of the person's own site may hold
 * unsaved work.
 */
export async function openServerPage(url: string): Promise<void> {
  await chrome.tabs.create({ url });
}
