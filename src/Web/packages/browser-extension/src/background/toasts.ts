import {
  InAppNotificationType,
  NotificationActionId,
  NotificationUrgency,
  type InAppNotificationDto,
} from "@nocturne/api-client";
import { resolveNotificationLabel } from "@nocturne/app/utils/notification-labels";
import type { Settings } from "../lib/settings";
import type { NotificationFeatures } from "../lib/target";

const EXTERNAL_TYPES = new Set<string>([InAppNotificationType.ExternalOperator, InAppNotificationType.ExternalApp]);

/** Chrome shows two buttons at most; Firefox shows none. */
const MAX_BUTTONS = 2;

export interface Toast {
  options: chrome.notifications.NotificationCreateOptions & { title: string; message: string };
  /** The action id each button runs, in button order. */
  actions: string[];
}

/** Whether the server says a device raises this notification, as the app does (`alert-notifications.svelte.ts`). */
export function isAlertNotification(notification: InAppNotificationDto): boolean {
  return notification.raisedOnDevice;
}

const PRIORITY: Record<NotificationUrgency, number> = {
  [NotificationUrgency.Urgent]: 2,
  [NotificationUrgency.Hazard]: 1,
  [NotificationUrgency.Warn]: 0,
  [NotificationUrgency.Info]: 0,
};

/**
 * The browser notification for an in-app notification, or null when the person turned that kind
 * off, here or in the site's bell settings. Where the browser can, an alert stays on screen until the person acts on it or closes it,
 * and the notification's actions are its buttons. An option the browser lacks is left out, since
 * Firefox refuses a notification that names one.
 */
export function toastFor(
  notification: InAppNotificationDto,
  settings: Settings,
  iconUrl: string,
  features: NotificationFeatures,
): Toast | null {
  const alert = isAlertNotification(notification);
  if (alert ? !settings.alertNotifications : !settings.otherNotifications || !notification.shownInBell) return null;

  const external = EXTERNAL_TYPES.has(notification.type ?? "");
  const senderName = notification.metadata?.["senderName"]?.toString();
  const buttons = external
    ? [{ actionId: NotificationActionId.Dismiss, title: "Dismiss" }]
    : (notification.actions ?? [])
        .filter((action) => action.actionId)
        .map((action) => ({ actionId: action.actionId!, title: resolveNotificationLabel(action.label) }));
  const shown = features.buttons ? buttons.slice(0, MAX_BUTTONS) : [];

  return {
    options: {
      type: chrome.notifications.TemplateType.BASIC,
      iconUrl,
      title: external
        ? (notification.title ?? "")
        : resolveNotificationLabel(notification.title) || "Notification",
      message: external ? (notification.subtitle ?? "") : resolveNotificationLabel(notification.subtitle),
      contextMessage: external && senderName ? `From ${senderName}` : undefined,
      priority: PRIORITY[notification.urgency ?? NotificationUrgency.Info] ?? 0,
      ...(features.stayOnScreen && {
        requireInteraction: alert || notification.urgency === NotificationUrgency.Urgent,
      }),
      ...(shown.length > 0 && { buttons: shown.map(({ title }) => ({ title })) }),
    },
    actions: shown.map(({ actionId }) => actionId),
  };
}
