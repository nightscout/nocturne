import { describe, expect, it } from "vitest";
import {
  InAppNotificationType,
  NotificationActionId,
  NotificationDestination,
  NotificationUrgency,
  type InAppNotificationDto,
} from "@nocturne/api-client";
import {
  notificationActionPlan,
  sortNotifications,
  type NotificationActionPlan,
} from "./notification-destinations";

function plan(
  destination?: NotificationDestination,
  metadata?: Record<string, unknown>,
  actionId = NotificationActionId.Ack
) {
  const notification: InAppNotificationDto = {
    id: "n1",
    type: InAppNotificationType.AlertFiring,
    metadata,
    shownInBell: true,
    raisedOnDevice: false,
  };
  return notificationActionPlan(notification, {
    actionId,
    destination,
  });
}

const METADATA = {
  alertRuleId: "r1",
  teamId: "t1",
  connectorId: "mylife",
  linkUrl: "https://app.example.com/plan",
};

const opened = (href: string): NotificationActionPlan => ({
  opens: { kind: "page", href },
  then: "read",
});

const PLANS: Record<NotificationDestination, NotificationActionPlan> = {
  [NotificationDestination.MealMatchReview]: {
    opens: { kind: "dialog", dialog: "meal-match-review" },
    then: "keep",
  },
  [NotificationDestination.ReleaseNotes]: {
    opens: { kind: "dialog", dialog: "release-notes" },
    then: "read",
  },
  [NotificationDestination.CompressionLows]: opened("/reports/data-quality/compression-lows"),
  [NotificationDestination.RejectedUploads]: opened("/reports/data-quality/rejected-uploads"),
  [NotificationDestination.TherapyProfile]: opened("/settings/profile"),
  [NotificationDestination.Connectors]: opened("/settings/connectors"),
  [NotificationDestination.Connector]: opened("/settings/connectors/mylife"),
  [NotificationDestination.Alerts]: opened("/alerts"),
  [NotificationDestination.PlatformSettings]: opened("/settings/admin?tab=integrations"),
  [NotificationDestination.ApiKeys]: {
    opens: { kind: "page", href: "/settings/connectors#api-tokens-section" },
    then: "archive",
  },
  [NotificationDestination.AlertRule]: opened("/alerts/r1"),
  [NotificationDestination.Team]: opened("/settings/members?team=t1"),
  [NotificationDestination.ExternalLink]: {
    opens: { kind: "link", href: "https://app.example.com/plan" },
    then: "archive",
  },
};

describe("notificationActionPlan", () => {
  it.each(Object.values(NotificationDestination))(
    "opens %s, and asks the server to run nothing",
    (destination) => {
      expect(plan(destination, METADATA)).toEqual(PLANS[destination]);
    }
  );

  it("sends an action with no destination to the server", () => {
    expect(plan()).toEqual({ opens: null, then: "run" });
  });

  it("runs nothing for an action that only opens something when an older server names no destination", () => {
    for (const actionId of [
      NotificationActionId.Review,
      NotificationActionId.ReleaseNotes,
      NotificationActionId.OpenConnectors,
      NotificationActionId.OpenAlerts,
      NotificationActionId.OpenPlatformSettings,
    ]) {
      expect(plan(undefined, METADATA, actionId), actionId).toEqual({
        opens: { kind: "page", href: "/notifications" },
        then: "keep",
      });
    }
    const notice = {
      type: InAppNotificationType.ExternalApp,
      metadata: METADATA,
      shownInBell: true,
      raisedOnDevice: false,
    };
    expect(notificationActionPlan(notice, { actionId: NotificationActionId.Navigate })).toEqual(
      PLANS[NotificationDestination.ExternalLink]
    );
  });

  it("opens no link that is not https", () => {
    expect(
      plan(NotificationDestination.ExternalLink, { linkUrl: "javascript:alert(1)" }).opens
    ).toBeNull();
  });

  it("opens the notifications page for a destination of a newer server", () => {
    for (const unknown of ["a_newer_page", "constructor"]) {
      expect(plan(unknown as NotificationDestination)).toEqual({
        opens: { kind: "page", href: "/notifications" },
        then: "keep",
      });
    }
  });
});

describe("sortNotifications", () => {
  it("puts the most urgent first, then the newest", () => {
    const sorted = sortNotifications([
      {
        id: "info-new",
        urgency: NotificationUrgency.Info,
        createdAt: "2026-12-10T12:00:00Z",
        shownInBell: true,
        raisedOnDevice: false,
      },
      {
        id: "urgent-old",
        urgency: NotificationUrgency.Urgent,
        createdAt: "2026-12-10T08:00:00Z",
        shownInBell: true,
        raisedOnDevice: false,
      },
      {
        id: "info-old",
        urgency: NotificationUrgency.Info,
        createdAt: "2026-12-10T09:00:00Z",
        shownInBell: true,
        raisedOnDevice: false,
      },
    ]);
    expect(sorted.map((n) => n.id)).toEqual(["urgent-old", "info-new", "info-old"]);
  });
});
