import { NotificationUrgency, type InAppNotificationDto } from "@nocturne/api-client";
import {
  isExternalNotice,
  notificationActionLabel,
  notificationSubtitle,
  notificationTitle,
} from "@nocturne/app/utils/notification-labels.svelte";
import type { Settings } from "../lib/settings";
import type { NotificationFeatures } from "../lib/target";

/** Chrome shows two buttons at most; Firefox shows none. */
const MAX_BUTTONS = 2;

export interface Toast {
  options: chrome.notifications.NotificationCreateOptions & { title: string; message: string };
  /** The action id each button runs, in button order. */
  actions: string[];
}

/** The browser's own locale and hour cycle. */
function browserFormat() {
  const { locale, hour12 } = new Intl.DateTimeFormat(navigator.language, {
    hour: "numeric",
  }).resolvedOptions();
  return { locale, hour12: hour12 ?? false };
}

/**
 * Whether the server says a device raises this notification, as the app does
 * (`alert-notifications.svelte.ts`).
 */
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
 * off, here or in the site's bell settings. Where the browser can, an alert stays on screen until
 * the person acts on it or closes it, and the actions the server serves this credential are its
 * buttons. An option the browser lacks is left out, since Firefox refuses a notification that names
 * one.
 */
export function toastFor(
  notification: InAppNotificationDto,
  settings: Settings,
  iconUrl: string,
  features: NotificationFeatures
): Toast | null {
  const alert = isAlertNotification(notification);
  if (
    alert ? !settings.alertNotifications : !settings.otherNotifications || !notification.shownInBell
  )
    return null;

  const external = isExternalNotice(notification);
  const senderName = notification.metadata?.["senderName"]?.toString();
  const buttons = (notification.actions ?? [])
    .filter((action) => action.actionId)
    .map((action) => ({
      actionId: action.actionId!,
      title: notificationActionLabel(notification, action),
    }));
  const shown = features.buttons ? buttons.slice(0, MAX_BUTTONS) : [];

  const format = browserFormat();

  return {
    options: {
      type: chrome.notifications.TemplateType.BASIC,
      iconUrl,
      title: notificationTitle(notification, format),
      message: notificationSubtitle(notification, format),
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
