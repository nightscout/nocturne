import { resolve } from "$app/paths";
import { InAppNotificationType, NotificationCategory } from "@nocturne/api-client";

/** Where a notification type is set up. */
export interface SetUpLink {
  label: string;
  href: string;
}

/** How the settings page names one notification type. */
export interface NotificationTypeCopy {
  name: string;
  description: string;
  setUp?: SetUpLink;
}

/** The heading of each template category, in the order the page shows them. */
export function categoryHeadings(): [NotificationCategory, string][] {
  return [
    [NotificationCategory.Alert, "Alerts"],
    [NotificationCategory.ActionRequired, "Things to do"],
    [NotificationCategory.Reminder, "Reminders"],
    [NotificationCategory.Informational, "Information"],
  ];
}

/**
 * The name, description and set-up link of each notification type. Built per call so it reads the
 * current locale.
 */
export function notificationTypeCopy(): Record<InAppNotificationType, NotificationTypeCopy> {
  const alertRules: SetUpLink = {
    label: "Alert rules",
    href: resolve("/(authenticated)/alerts"),
  };

  return {
    [InAppNotificationType.AlertFiring]: {
      name: "Alerts from alert rules",
      description: "An alert from an alert rule with an in-app channel that sends to you.",
      setUp: alertRules,
    },
    [InAppNotificationType.AlertUnevaluable]: {
      name: "Alert rule cannot run",
      description: "An alert rule cannot run as set, so it sends no alerts.",
    },
    [InAppNotificationType.AlertHeld]: {
      name: "Alert rule has no usable data",
      description: "An alert rule got no usable data for 24 hours, so it cannot send alerts.",
    },
    [InAppNotificationType.AlertChannelNotSending]: {
      name: "Alert channel does not send",
      description: "A channel of an alert rule stopped, or it has no recipient.",
    },
    [InAppNotificationType.AlertsDeviceClockAhead]: {
      name: "Device clock is ahead",
      description:
        "A device sent data with a time after the current time. Alerts do not use this data.",
    },
    [InAppNotificationType.TeamStaffWaiting]: {
      name: "Team staff wait for approval",
      description: "The staff of a team wait for you to approve their access to this site.",
    },
    [InAppNotificationType.TeamStaffJoined]: {
      name: "New team staff",
      description: "New staff of a team can see this site.",
    },
    [InAppNotificationType.TeamRenamed]: {
      name: "Team has a new name",
      description: "A team that can see this site has a new name.",
    },
    [InAppNotificationType.SystemUpdateAvailable]: {
      name: "Nocturne update",
      description: "A new release of Nocturne is available.",
    },
    [InAppNotificationType.SystemReleaseInstalled]: {
      name: "Nocturne is updated",
      description: "This server now runs a new release of Nocturne.",
    },
    [InAppNotificationType.SystemRelayEnding]: {
      name: "Nocturne Relay stops",
      description:
        "The Nocturne Relay plan of this server is not paid, so alerts that go through the relay stop.",
    },
    [InAppNotificationType.SystemRelayOutage]: {
      name: "Nocturne Relay does not send alerts",
      description:
        "Nocturne Relay stopped or started to send alerts again. While it does not send them, alerts go to the fallback channels.",
    },
    [InAppNotificationType.SystemFallbackFailed]: {
      name: "Fallback channel does not work",
      description:
        "A fallback channel did not get a message. An alert would not arrive there either.",
    },
    [InAppNotificationType.SystemRelayDiscordNotLinked]: {
      name: "Discord alerts do not arrive",
      description:
        "Nocturne Relay has no link for your Discord account, so your Discord alerts go to the fallback channels.",
    },
    [InAppNotificationType.SystemInstanceKeyChanged]: {
      name: "Secrets to enter again",
      description: "Nocturne cannot read some saved secrets of this site.",
    },
    [InAppNotificationType.SystemInstanceKeyChangedPlatform]: {
      name: "Platform credentials to enter again",
      description: "Nocturne cannot read some saved credentials of this server.",
    },
    [InAppNotificationType.SystemKeyRingUnencrypted]: {
      name: "Server keys not encrypted",
      description:
        "The keys that protect secrets on this server are not encrypted in the database.",
    },
    [InAppNotificationType.ConnectorSignInNeeded]: {
      name: "Connector sign-in needed",
      description: "A connector gets no data until you act on its sign-in.",
    },
    [InAppNotificationType.SystemDatabaseDiskLow]: {
      name: "Disk almost full",
      description: "The disk that holds the database has less than 2 GB free.",
    },
    [InAppNotificationType.ConnectorInsulinUnread]: {
      name: "Dose or basal program not read",
      description:
        "A connector could not read a dose of the last 24 hours, or the active basal program.",
    },
    [InAppNotificationType.DataRejectedUploads]: {
      name: "Uploads not stored",
      description:
        "An uploader sent a record that Nocturne could not store, or a change that an upload is not allowed to make.",
    },
    [InAppNotificationType.ProfileRawMmolValues]: {
      name: "Profile values look like mmol/L",
      description: "Some target or ISF values look like mmol/L values stored as mg/dL.",
    },
    [InAppNotificationType.MealMatchingSuggestedMatch]: {
      name: "Meal matches",
      description: "A MyFitnessPal food entry possibly matches a carb entry.",
      setUp: {
        label: "MyFitnessPal connector",
        href: resolve("/(authenticated)/settings/connectors/[connector]", {
          connector: "myfitnesspal",
        }),
      },
    },
    [InAppNotificationType.GlucoseCompressionLowReview]: {
      name: "Compression lows to review",
      description: "Nocturne found possible compression lows during the night.",
      setUp: {
        label: "Data quality",
        href: resolve("/(authenticated)/settings/data-quality"),
      },
    },
    [InAppNotificationType.ExternalOperator]: {
      name: "Notices from the operator",
      description: "Notices from the operator of this server.",
    },
    [InAppNotificationType.ExternalApp]: {
      name: "Notices from apps",
      description: "Notices from the apps that you connected.",
    },
    [InAppNotificationType.MembershipRequested]: {
      name: "Access requests",
      description: "A person wants to become a member of this site.",
    },
    [InAppNotificationType.MembershipApproved]: {
      name: "Access approved",
      description: "A site approved your request to become a member.",
    },
    [InAppNotificationType.MembershipDenied]: {
      name: "Access refused",
      description: "A site refused your request to become a member.",
    },
    [InAppNotificationType.SharingLinkRotated]: {
      name: "Sharing link replaced",
      description: "Your public sharing link does not open your data now.",
    },
    [InAppNotificationType.ApiKeyRotation]: {
      name: "API key to replace",
      description: "An app uses an API key with full access.",
    },
    [InAppNotificationType.ApiKeyStoredInRecords]: {
      name: "API key found in records",
      description: "An API key that still works was in the text of old records.",
    },
    [InAppNotificationType.ApiKeyRefused]: {
      name: "Refused keys",
      description:
        "An app or a device sends a key that is wrong, revoked or expired, or the key of a paused member.",
    },
    [InAppNotificationType.ConnectorDeviceClockDeviation]: {
      name: "Device clock deviation corrected",
      description: "Nocturne corrected the times of data from a device with a wrong clock.",
    },
    [InAppNotificationType.ConnectorDeclaredZoneChanged]: {
      name: "Timezone changed",
      description: "Your connected account sends a different timezone.",
    },
    [InAppNotificationType.ConnectorSourceEnding]: {
      name: "Connected service ends",
      description: "A service that a connector of this site uses ends soon.",
    },
    [InAppNotificationType.ConnectorFingerSticksOnly]: {
      name: "No sensor readings",
      description: "This site gets finger sticks but no sensor readings.",
    },
  };
}
