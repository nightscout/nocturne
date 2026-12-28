import type { InAppNotificationDto } from "@nocturne/api-client";
import { createSystemNotification } from "#lib/audio/alarm-sounds.js";
import { chartFormat } from "#lib/utils/formatting.js";
import { notificationSubtitle, notificationTitle } from "#lib/utils/notification-labels.svelte.js";
import { WebSocketClient } from "#lib/websocket/websocket-client.svelte.js";
import { BROWSER_SOCKET_TIMING } from "#lib/websocket/socket-options.js";

// eslint-disable-next-line svelte/prefer-svelte-reactivity -- bookkeeping, nothing renders from it
const shown = new Map<string, Notification>();

/**
 * Raises a newly created notification the server marks `raisedOnDevice` as a system notification:
 * the "this device" delivery of an alert. Called for a create only, so an alert marked read or
 * updated elsewhere is not raised again. `granted` is the reader's scopes, as
 * `notificationSubtitle` takes them.
 */
export function raiseAlertNotification(
  notification: InAppNotificationDto,
  granted?: readonly string[]
): void {
  const id = notification.id;
  if (!notification.raisedOnDevice || !id || shown.has(id)) return;
  const format = chartFormat();
  const raised = createSystemNotification(
    notificationTitle(notification, format),
    notificationSubtitle(notification, format, granted),
    `alert-${id}`,
    false
  );
  if (raised) shown.set(id, raised);
}

/** Closes the system notification of an alert that was resolved, acknowledged or dismissed. */
export function closeAlertNotification(notification: InAppNotificationDto): void {
  if (!notification.id) return;
  shown.get(notification.id)?.close();
  shown.delete(notification.id);
}

/**
 * Listens for alerts on this person's account on a page outside the authenticated layout, whose
 * realtime store does this everywhere else, so a test alert reaches the page the way a real one
 * reaches the app. Returns the function that stops listening.
 */
export function listenForAlertNotifications(
  granted: () => readonly string[] | undefined
): () => void {
  const client = new WebSocketClient({
    url: window.location.origin,
    ...BROWSER_SOCKET_TIMING,
  });
  client.on("notificationCreated", (created) => raiseAlertNotification(created, granted()));
  client.on("notificationArchived", closeAlertNotification);
  client.connect();
  return () => client.destroy();
}
