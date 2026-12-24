import type { InAppNotificationDto } from "@nocturne/api-client";
import { nocturne } from "../lib/api";
import { openServerPage, runNotificationAction } from "../lib/notification-actions";
import type { Link } from "../lib/session";
import { readSettings } from "../lib/settings";
import { NOTIFICATION_FEATURES } from "../lib/target";
import { toastFor } from "./toasts";

const PREFIX = "nocturne:";
const RAISED_KEY = "raised";

/**
 * Every active in-app notification the extension has seen, keyed by id, whether or not it showed
 * a browser notification for it, so that closing one, or a restart, never raises it again. An
 * entry goes when the notification leaves the active list.
 */
type Raised = Record<string, { notification: InAppNotificationDto; actions: string[] }>;

async function readRaised(): Promise<Raised> {
  const stored = await chrome.storage.local.get<{ [RAISED_KEY]?: Raised }>(RAISED_KEY);
  return stored[RAISED_KEY] ?? {};
}

async function updateRaised<T>(change: (raised: Raised) => T): Promise<T> {
  return navigator.locks.request("nocturne-raised", async () => {
    const raised = await readRaised();
    const result = change(raised);
    await chrome.storage.local.set({ [RAISED_KEY]: raised });
    return result;
  });
}


export function toastId(notificationId: string): string {
  return `${PREFIX}${notificationId}`;
}

function notificationIdOf(toast: string): string | null {
  return toast.startsWith(PREFIX) ? toast.slice(PREFIX.length) : null;
}

/** Shows a new in-app notification, as the list serves it, as a browser notification, once. A read one is only recorded. */
async function raise(notification: InAppNotificationDto): Promise<void> {
  const id = notification.id;
  if (!id) return;
  const settings = await readSettings();
  const toast = notification.readAt
    ? null
    : toastFor(notification, settings, chrome.runtime.getURL("icons/icon-128.png"), NOTIFICATION_FEATURES);
  const isNew = await updateRaised((raised) => {
    if (raised[id]) return false;
    raised[id] = { notification, actions: toast?.actions ?? [] };
    return true;
  });
  if (isNew && toast) await chrome.notifications.create(toastId(id), toast.options);
}

/** Takes a notification's browser notification off the screen; it is not raised again. */
export async function withdraw(notificationId: string): Promise<void> {
  await chrome.notifications.clear(toastId(notificationId));
}

/** The notification is no longer active: archived, resolved, acknowledged or dismissed. */
export async function forget(notificationId: string): Promise<void> {
  await withdraw(notificationId);
  await updateRaised((raised) => {
    delete raised[notificationId];
  });
}

/**
 * Brings the browser notifications in line with the active list after the extension was away
 * (started, reconnected): ones that left it are withdrawn, and new ones since the link are raised.
 */
export async function reconcile(active: InAppNotificationDto[], link: Link): Promise<void> {
  const activeIds = new Set(active.map((n) => n.id).filter((id): id is string => !!id));
  const raised = await readRaised();
  for (const id of Object.keys(raised)) {
    if (!activeIds.has(id)) await forget(id);
  }
  for (const notification of active) {
    const id = notification.id;
    if (!id || raised[id]) continue;
    const createdAt = notification.createdAt ? Date.parse(notification.createdAt) : 0;
    if (createdAt >= link.linkedAt) await raise(notification);
    else await updateRaised((r) => void (r[id] ??= { notification, actions: [] }));
  }
}

/** A button on a browser notification (Chrome only) runs the in-app notification's action, as its button in the app would. */
export async function pressButton(toast: string, index: number): Promise<void> {
  const id = notificationIdOf(toast);
  if (!id) return;
  const entry = (await readRaised())[id];
  const actionId = entry?.actions[index];
  const action = entry?.notification.actions?.find((served) => served.actionId === actionId);
  if (!entry || !action) return;
  await withdraw(id);
  const page = await runNotificationAction(await nocturne(), entry.notification, action);
  if (page) await openServerPage(page);
}

/** Clicking a browser notification opens the site and marks the notification read. */
export async function open(toast: string): Promise<void> {
  const id = notificationIdOf(toast);
  if (!id) return;
  await withdraw(id);
  const api = await nocturne();
  await openServerPage(`${api.server}/`);
  await api.notifications.markAsRead(id);
}

/** Unlinked: nothing from the old site stays on screen. */
export async function clearAll(): Promise<void> {
  for (const id of Object.keys(await readRaised())) await withdraw(id);
  await chrome.storage.local.remove(RAISED_KEY);
}
