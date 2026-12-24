import {
  NotificationActionId,
  NotificationDestination,
  NotificationUrgency,
  type InAppNotificationDto,
  type NotificationActionDto,
} from "@nocturne/api-client";
import { resolve } from "$app/paths";
import { isExternalNotice } from "#lib/utils/notification-labels.svelte.js";
import { metadataText } from "#lib/utils/notification-metadata.js";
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

/** What a client opens. `href` is a page of the app, or for `link` a page outside it. */
type Opening =
  | { kind: "page"; href: string }
  | { kind: "link"; href: string }
  | { kind: "dialog"; dialog: "meal-match-review" | "release-notes" };

/**
 * What a client does for a press of an action.
 *
 * - `opens`: the page, link or dialog to open, or null. Each page is resolved here, from a literal,
 *   so the route is checked; a host whose `$app/paths` points at another origin (the browser
 *   extension) gets that origin's URL.
 * - `then`: what happens to the notification. `run` sends the action to the server, `read` marks the
 *   notification read, `archive` dismisses it, and `keep` leaves it. Only `run` needs more than the
 *   right to see the notification, and the server serves only the actions this credential can run.
 */
export interface NotificationActionPlan {
  opens: Opening | null;
  then: "run" | "read" | "archive" | "keep";
}

const page = (href: string, then: "read" | "archive" = "read"): NotificationActionPlan => ({
  opens: { kind: "page", href },
  then,
});

type Metadata = InAppNotificationDto["metadata"];

const DESTINATIONS: Record<
  NotificationDestination,
  (metadata: Metadata) => NotificationActionPlan
> = {
  // Accepting or dismissing the match in the dialog archives the notification.
  [NotificationDestination.MealMatchReview]: () => ({
    opens: { kind: "dialog", dialog: "meal-match-review" },
    then: "keep",
  }),
  [NotificationDestination.ReleaseNotes]: () => ({
    opens: { kind: "dialog", dialog: "release-notes" },
    then: "read",
  }),
  [NotificationDestination.CompressionLows]: () =>
    page(resolve("reports/data-quality/compression-lows")),
  [NotificationDestination.RejectedUploads]: () =>
    page(resolve("reports/data-quality/rejected-uploads")),
  [NotificationDestination.TherapyProfile]: () => page(resolve("settings/profile")),
  [NotificationDestination.Connectors]: () => page(resolve("settings/connectors")),
  [NotificationDestination.Connector]: (metadata) => {
    const connectorId = metadataText(metadata, "connectorId");
    return page(
      connectorId ? resolve(`settings/connectors/${connectorId}`) : resolve("settings/connectors")
    );
  },
  [NotificationDestination.Alerts]: () => page(resolve("alerts")),
  [NotificationDestination.PlatformSettings]: () =>
    page(resolve("settings/admin?tab=integrations")),
  // The notice has no other action, so opening the keys is also what clears it.
  [NotificationDestination.ApiKeys]: () =>
    page(resolve("settings/connectors#api-tokens-section"), "archive"),
  [NotificationDestination.AlertRule]: (metadata) => {
    const ruleId = metadataText(metadata, "alertRuleId");
    return page(ruleId ? resolve(`alerts/${ruleId}`) : resolve("alerts"));
  },
  [NotificationDestination.Team]: (metadata) => {
    const teamId = metadataText(metadata, "teamId");
    return page(teamId ? resolve(`settings/members?team=${teamId}`) : resolve("settings/members"));
  },
  [NotificationDestination.ExternalLink]: (metadata) => {
    const url = metadataText(metadata, "linkUrl");
    return {
      opens: url?.startsWith("https://") ? { kind: "link", href: url } : null,
      then: "archive",
    };
  },
};

/**
 * The actions that only ever open something. A server older than `destination` serves them without
 * one, and the browser extension updates before the servers it links to.
 */
const OPENS_ONLY: ReadonlySet<string> = new Set([
  NotificationActionId.Review,
  NotificationActionId.ReleaseNotes,
  NotificationActionId.OpenConnectors,
  NotificationActionId.OpenAlerts,
  NotificationActionId.OpenPlatformSettings,
]);

function destinationOf(
  notification: InAppNotificationDto,
  action: NotificationActionDto
): NotificationDestination | undefined {
  if (action.destination) return action.destination;
  return isExternalNotice(notification) && action.actionId === NotificationActionId.Navigate
    ? NotificationDestination.ExternalLink
    : undefined;
}

/** What a press of `action` does, from the destination the server serves on it. */
export function notificationActionPlan(
  notification: InAppNotificationDto,
  action: NotificationActionDto
): NotificationActionPlan {
  const list = { opens: { kind: "page", href: resolve("notifications") }, then: "keep" } as const;
  const destination = destinationOf(notification, action);
  if (!destination) {
    return OPENS_ONLY.has(action.actionId ?? "") ? list : { opens: null, then: "run" };
  }
  // A newer server can name a destination this client does not have.
  return Object.hasOwn(DESTINATIONS, destination)
    ? DESTINATIONS[destination](notification.metadata)
    : list;
}
