import {
  InAppNotificationType,
  NotificationActionId,
  NotificationUrgency,
  type InAppNotificationDto,
} from "@nocturne/api-client";
import { resolve } from "$app/paths";
import { compareUrgency } from "#lib/utils/notification-urgency.js";

/** Most urgent first, then newest first. */
export function sortNotifications(
  notifications: readonly InAppNotificationDto[]
): InAppNotificationDto[] {
  return [...notifications].sort((a, b) => {
    const byUrgency = compareUrgency(
      b.urgency ?? NotificationUrgency.Info,
      a.urgency ?? NotificationUrgency.Info
    );
    if (byUrgency !== 0) return byUrgency;
    const timeA = a.createdAt ? Date.parse(a.createdAt) : 0;
    const timeB = b.createdAt ? Date.parse(b.createdAt) : 0;
    return timeB - timeA;
  });
}

/**
 * Where an in-app notification's action leads when it does not run on the server. Each page is
 * resolved here, from a literal, so the route is checked; a host whose `$app/paths` points at
 * another origin (the Chrome extension) gets that origin's URL.
 *
 * - `page`: the notification is marked read and the host opens `href`.
 * - `link`: the notification is marked read; in the app the action's button is a link to `href`
 *   (`NotificationItem` renders it), so only a host that runs the action elsewhere opens it.
 * - `dialog`: the app opens one of its dialogs (`NotificationDialogs`); only `release-notes` marks
 *   the notification read.
 *
 * Null means the server runs the action (`POST /api/v4/notifications/{id}/actions/{actionId}`),
 * which archives the notification.
 */
export type NotificationDestination =
  | { kind: "page"; href: string }
  | { kind: "link"; href: string }
  | { kind: "dialog"; dialog: "meal-match-review" | "release-notes" };

function instanceKeyPage(actionId: string): string | null {
  switch (actionId) {
    case NotificationActionId.OpenConnectors:
      return resolve("settings/connectors");
    case NotificationActionId.OpenAlerts:
      return resolve("alerts");
    case NotificationActionId.OpenPlatformSettings:
      return resolve("settings/admin?tab=integrations");
    default:
      return null;
  }
}

function metadataText(notification: InAppNotificationDto, key: string): string | undefined {
  return notification.metadata?.[key]?.toString() || undefined;
}

export function notificationDestination(
  notification: InAppNotificationDto,
  actionId: string
): NotificationDestination | null {
  const type = notification.type;

  if (
    type === InAppNotificationType.MealMatchingSuggestedMatch &&
    actionId === NotificationActionId.Review
  ) {
    return { kind: "dialog", dialog: "meal-match-review" };
  }

  // Running the server action would only archive it; the notification auto-archives once its
  // suggestions are resolved.
  if (
    type === InAppNotificationType.GlucoseCompressionLowReview &&
    actionId === NotificationActionId.Review
  ) {
    return { kind: "page", href: resolve("reports/data-quality/compression-lows") };
  }

  // The notice stays until the owner dismisses it or a newer one supersedes it.
  if (actionId === NotificationActionId.ReleaseNotes)
    return { kind: "dialog", dialog: "release-notes" };

  if (
    type === InAppNotificationType.AlertChannelNotSending &&
    actionId === NotificationActionId.OpenRule
  ) {
    const ruleId = metadataText(notification, "alertRuleId");
    return { kind: "link", href: ruleId ? resolve(`alerts/${ruleId}`) : resolve("alerts") };
  }

  if (
    (type === InAppNotificationType.TeamStaffWaiting ||
      type === InAppNotificationType.TeamStaffJoined) &&
    actionId === NotificationActionId.OpenTeam
  ) {
    const teamId = metadataText(notification, "teamId");
    return {
      kind: "link",
      href: teamId ? resolve(`settings/members?team=${teamId}`) : resolve("settings/members"),
    };
  }

  if (
    type === InAppNotificationType.DataRejectedUploads &&
    actionId === NotificationActionId.Review
  ) {
    return { kind: "page", href: resolve("reports/data-quality/rejected-uploads") };
  }

  if (
    type === InAppNotificationType.ProfileRawMmolValues &&
    actionId === NotificationActionId.Review
  ) {
    return { kind: "page", href: resolve("settings/profile") };
  }

  // A connector asking for a new sign-in is answered in its settings page, which the server
  // cannot open; the notice comes down by itself once a sync no longer asks.
  if (
    (type === InAppNotificationType.ConnectorReconnectRequired ||
      type === InAppNotificationType.ConnectorReconnectSoon) &&
    actionId === NotificationActionId.Open &&
    notification.sourceId
  ) {
    return {
      kind: "page",
      href: resolve(`settings/connectors/${notification.sourceId.toLowerCase()}`),
    };
  }

  if (
    type === InAppNotificationType.SystemInstanceKeyChanged ||
    type === InAppNotificationType.SystemInstanceKeyChangedPlatform
  ) {
    const href = instanceKeyPage(actionId);
    if (href) return { kind: "page", href };
  }

  return null;
}
