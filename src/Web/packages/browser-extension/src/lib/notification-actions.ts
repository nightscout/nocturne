import {
  InAppNotificationType,
  NotificationActionId,
  type InAppNotificationDto,
  type NotificationsClient,
} from "@nocturne/api-client";
import { notificationDestination } from "@nocturne/app/components/layout/notification-destinations.ts";
import { resolve } from "./sveltekit/app-paths";

/**
 * Runs an in-app notification's action the way the app does (`notificationDestination`) and
 * answers with the page of the linked server to open, if any. The app's dialogs live on its
 * notifications page, so an action that opens one there opens that page here.
 *
 * `rendersLinks` is true where `NotificationItem` draws the action, whose link button has
 * already opened the page of a `link` action.
 */
export async function runNotificationAction(
  api: { notifications: Pick<NotificationsClient, "dismissNotification" | "executeAction" | "markAsRead"> },
  notification: InAppNotificationDto,
  actionId: string,
  { rendersLinks = false }: { rendersLinks?: boolean } = {},
): Promise<string | null> {
  const id = notification.id;
  if (!id) return null;

  const destination = notificationDestination(notification, actionId);
  if (!destination) {
    // The extension's credential holds device.notify, not alerts.readwrite, so the server runs an
    // action only on an alert.firing notification for it (NotificationsController.ExecuteAction).
    // On the server the dismiss and navigate actions only archive, which the archive endpoint does
    // without a scope (the item's link has opened the navigate action's page). Any other action
    // opens the site's notifications page, where the person's own session runs it.
    if (actionId === NotificationActionId.Dismiss || actionId === NotificationActionId.Navigate) {
      await api.notifications.dismissNotification(id);
      return null;
    }
    if (notification.type !== InAppNotificationType.AlertFiring) return resolve("notifications");
    await api.notifications.executeAction(id, actionId);
    return null;
  }

  const markRead = destination.kind !== "dialog" || destination.dialog === "release-notes";
  if (markRead) await api.notifications.markAsRead(id);
  if (destination.kind === "link" && rendersLinks) return null;
  return destination.kind === "dialog" ? resolve("notifications") : destination.href;
}

/**
 * Opens a page in a new tab. Not in a tab already on that site: `tabs.query` ignores its `url`
 * filter for a site the extension has no access to, and a tab of the person's own site may hold
 * unsaved work.
 */
export async function openServerPage(url: string): Promise<void> {
  await chrome.tabs.create({ url });
}
