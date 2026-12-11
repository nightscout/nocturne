import { describe, expect, it } from "vitest";
import {
  InAppNotificationType,
  NotificationActionId,
  NotificationUrgency,
  type InAppNotificationDto,
} from "@nocturne/api-client";
import { notificationDestination, sortNotifications } from "./notification-destinations";

function notification(
  type: InAppNotificationType,
  metadata?: Record<string, unknown>
): InAppNotificationDto {
  return { id: "n1", type, metadata, shownInBell: true, raisedOnDevice: false };
}

describe("notificationDestination", () => {
  it("leaves an alert's acknowledge to the server", () => {
    expect(
      notificationDestination(
        notification(InAppNotificationType.AlertFiring),
        NotificationActionId.Ack
      )
    ).toBeNull();
  });

  it("opens the review page of a compression-low notice rather than archiving it", () => {
    expect(
      notificationDestination(
        notification(InAppNotificationType.GlucoseCompressionLowReview),
        NotificationActionId.Review
      )
    ).toEqual({
      kind: "page",
      href: "/reports/data-quality/compression-lows",
    });
  });

  it("names the page of a link action from the notification's metadata", () => {
    expect(
      notificationDestination(
        notification(InAppNotificationType.AlertChannelNotSending, { alertRuleId: "r1" }),
        NotificationActionId.OpenRule
      )
    ).toEqual({ kind: "link", href: "/alerts/r1" });
    expect(
      notificationDestination(
        notification(InAppNotificationType.TeamStaffWaiting, { teamId: "t1" }),
        NotificationActionId.OpenTeam
      )
    ).toEqual({ kind: "link", href: "/settings/members?team=t1" });
  });

  it("opens the settings page an instance-key notice names, and nothing it does not", () => {
    const notice = notification(InAppNotificationType.SystemInstanceKeyChanged);
    expect(notificationDestination(notice, NotificationActionId.OpenConnectors)).toEqual({
      kind: "page",
      href: "/settings/connectors",
    });
    expect(notificationDestination(notice, NotificationActionId.Dismiss)).toBeNull();
    expect(notificationDestination(notice, "constructor")).toBeNull();
  });

  it("opens a dialog for a meal match review and for release notes", () => {
    expect(
      notificationDestination(
        notification(InAppNotificationType.MealMatchingSuggestedMatch),
        NotificationActionId.Review
      )
    ).toEqual({
      kind: "dialog",
      dialog: "meal-match-review",
    });
    expect(
      notificationDestination(
        notification(InAppNotificationType.SystemReleaseInstalled),
        NotificationActionId.ReleaseNotes
      )
    ).toEqual({
      kind: "dialog",
      dialog: "release-notes",
    });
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
