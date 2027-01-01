import {
  InAppNotificationType,
  NotificationActionId,
  NotificationLabel,
  RefusedKeyKind,
  type InAppNotificationDto,
  type NotificationActionDto,
} from "@nocturne/api-client";
import { parseDate } from "@internationalized/date";
import { formatClockTime, type ChartFormat } from "@nocturne/charts/core";
import { canChangeAlertRules } from "#lib/authorization/alert-rules.js";
import { satisfiesScope } from "#lib/authorization/scopes.js";
import { toDayString } from "./date-range.js";
import { metadataNumber, metadataText } from "./notification-metadata.js";
import { pluralFor } from "./plural-for.js";
import { isStringEnumMember } from "./type-guards.js";

// Some notifications are created by the backend with i18n keys for their title,
// subtitle, and action labels (the backend has no copy layer; per project
// convention strings live on the frontend). This maps those keys to human text.
// Any value not in the map is returned unchanged, so notifications that already
// carry human-readable text render as-is. The desktop app shows a shorter text
// of its own: see DeviceNotificationText in the API.
const labelTexts = (): Record<NotificationLabel, string> => ({
  [NotificationLabel.CompressionLowDetected]: "Compression low detected",
  [NotificationLabel.CompressionLowDetectedSubtitle]:
    "Possible overnight compression lows are ready to review",
  [NotificationLabel.Review]: "Review",
  [NotificationLabel.ReleaseNotes]: "Release notes",
  [NotificationLabel.UpdateAvailable]: "A Nocturne update is available",
  [NotificationLabel.InstanceKeyChanged]: "Enter some secrets again",
  [NotificationLabel.InstanceKeyChangedPlatform]: "Enter the platform credentials again",
  [NotificationLabel.KeyRingUnencrypted]: "Set DATA_PROTECTION_KEY on the server",
  [NotificationLabel.KeyRingUnencryptedSubtitle]:
    "The keys that protect authenticator app secrets, sign-in provider (OIDC) client secrets and the server signing key are not encrypted in the database. A person with a copy of the database can read them. Set DATA_PROTECTION_KEY on the server. Then start Nocturne again.",
  [NotificationLabel.DatabaseDiskLow]: "The disk of the database is almost full",
  [NotificationLabel.DatabaseDiskLowSubtitle]:
    "Less than 2 GB is free on the disk that holds the database. When the disk is full, Nocturne stops: it stores no readings and sends no alerts. Make space on this disk.",
  [NotificationLabel.OpenConnectors]: "Open connectors",
  [NotificationLabel.OpenConnector]: "Open the connector",
  [NotificationLabel.MyLifeCloudEnding]: "mylife Cloud ends",
  [NotificationLabel.MyLifeCloudEndingSubtitle]:
    "The end date is December 31, 2026 in Australia and Canada, and soon in other countries. Open the mylife connector to copy your older history while mylife Cloud answers. The page also tells you how to get new data through Glooko.",
  [NotificationLabel.FingerSticksOnly]: "Glucose alerts need a sensor",
  [NotificationLabel.FingerSticksOnlySubtitle]:
    "Nocturne gets finger sticks from Tidepool, but no sensor readings. Glucose alerts and time in range use only sensor readings, so they do not work without a sensor. Nocturne shows your finger sticks as BG checks.",
  [NotificationLabel.OpenAlerts]: "Open alerts",
  [NotificationLabel.AlertUnevaluableSubtitle]:
    "This rule cannot run as set, so it sends no alerts.",
  [NotificationLabel.AlertPartlyUnevaluableSubtitle]:
    "This rule sends alerts, but its auto-resolve or smart snooze conditions cannot run as set.",
  [NotificationLabel.AlertRepeatUnevaluableSubtitle]:
    "This rule sends alerts, but its repeat settings cannot run as set, so it sends each alert one time only.",
  [NotificationLabel.AlertNoLevelZeroChannelSubtitle]:
    "No level 0 channel of this rule sends, so the first alert goes to the next level that has a channel that sends.",
  [NotificationLabel.AlertHeldSubtitle]:
    "This rule has waited 24 hours for usable data, so it cannot send alerts until usable data comes back.",
  [NotificationLabel.AlertHeldClosedSubtitle]:
    "This alert had no usable data for 24 hours, so Nocturne closes the alert. The rule cannot send alerts until usable data comes back.",
  [NotificationLabel.AlertForecastOffSubtitle]:
    "This rule uses the glucose forecast, but there is no forecast because a therapy setting is not set.",
  [NotificationLabel.AlertOpenExerciseSubtitle]:
    "This rule uses an exercise that started more than 24 hours ago and has no recorded end. Nocturne does not know if the exercise is still active, so this rule possibly does not work as set.",
  [NotificationLabel.AlertOpenExerciseSilentSubtitle]:
    "This rule uses an exercise that started more than 24 hours ago and has no recorded end. Nocturne does not know if the exercise is still active, so this rule cannot send alerts.",
  [NotificationLabel.AlertOpenPumpConnectionSubtitle]:
    "This rule uses a pump connection problem that started more than 24 hours ago and has no recorded end. Nocturne does not know if the problem is still active, so this rule possibly does not work as set.",
  [NotificationLabel.AlertOpenPumpConnectionSilentSubtitle]:
    "This rule uses a pump connection problem that started more than 24 hours ago and has no recorded end. Nocturne does not know if the problem is still active, so this rule cannot send alerts.",
  [NotificationLabel.AlertChannelStopped]: "An alert channel stopped",
  [NotificationLabel.AlertChannelStoppedSubtitle]: "An alert channel stopped.",
  [NotificationLabel.AlertChannelNoRecipient]: "An alert channel has no recipient",
  [NotificationLabel.AlertChannelNoRecipientSubtitle]: "An alert channel has no recipient.",
  [NotificationLabel.OpenPlatformSettings]: "Open platform settings",
  [NotificationLabel.ReleaseInstalled]: "Nocturne is updated",
  [NotificationLabel.RelayEnding]: "Nocturne Relay stops",
  [NotificationLabel.RelayDown]: "Nocturne Relay does not send alerts",
  [NotificationLabel.RelayRestored]: "Nocturne Relay sends alerts again",
  [NotificationLabel.FallbackFailed]: "A fallback channel does not work",
  [NotificationLabel.RelayDiscordNotLinked]: "Your Discord alerts do not arrive",
  [NotificationLabel.TeamRenamed]: "A team has a new name",
  [NotificationLabel.TeamStaffJoined]: "A team has new staff",
  [NotificationLabel.TeamStaffWaiting]: "Team staff are waiting for your approval",
  [NotificationLabel.ShareLinkRotated]: "Your sharing link was replaced",
  [NotificationLabel.ShareLinkRotatedSubtitle]:
    "The previous link no longer opens your data. Go to Public access in settings to create a new link, then send it to anyone who was using the old one.",
  // The release that first ran the share-token rotation filed these keys before they were renamed
  // to share_link_rotated. Keep them mapped for as long as those rows can exist, or the owners who
  // were notified see the raw key.
  [NotificationLabel.ShareLinkReset]: "Your sharing link was replaced",
  [NotificationLabel.ShareLinkResetSubtitle]:
    "The previous link no longer opens your data. Go to Public access in settings to create a new link, then send it to anyone who was using the old one.",
  [NotificationLabel.DeviceClockDeviation]: "Device clock deviation corrected",
  [NotificationLabel.DeviceClockDeviationSubtitle]:
    "A connected account's device clock ran at a different offset from its timezone for a while. Affected timestamps are adjusted as that data syncs, so some historical entries may shift.",
  [NotificationLabel.DeviceClockAhead]: "A device clock is ahead",
  [NotificationLabel.DeviceClockAheadSubtitle]:
    "A device sent data with a time more than 5 minutes after the current time. Alerts do not use this data until the current time is near that time. Set the clock on the device to the correct time.",
  [NotificationLabel.DeclaredZoneChanged]: "Timezone updated from your connected account",
  [NotificationLabel.RejectedUploads]: "Some uploads could not be stored",
  [NotificationLabel.RejectedUploadsSubtitle]:
    "An uploader or a connector sent a record that Nocturne could not store, or could store only in part. Most uploaders show it as saved. Open Rejected uploads to see what is not in your data.",
  [NotificationLabel.DosesUnread]: "Nocturne could not read a dose",
  [NotificationLabel.DosesUnreadSubtitle]:
    "The amount of insulin is missing from your data, so insulin on board is possibly too low. Check the dose in the app of your pump or pen.",
  [NotificationLabel.BasalProgramUnread]: "Nocturne could not read your basal program",
  [NotificationLabel.BasalProgramUnreadSubtitle]:
    "Nocturne could not read a rate in the active basal program, so the basal rate in Nocturne is possibly wrong.",
  [NotificationLabel.ConnectorSignInNeeded]: "A connector needs your action to sign in",
  [NotificationLabel.ConnectorSignInNeededSubtitle]:
    "Nocturne gets no data from it until you act. Open the connectors to see what to do.",
  [NotificationLabel.RawMmolProfileValues]: "Some profile values look like mmol/L",
  [NotificationLabel.RawMmolProfileValuesSubtitle]:
    "Some target or ISF values look like mmol/L values stored as mg/dL. These values change insulin and alert calculations. Go to your profile settings to check and correct them.",
  [NotificationLabel.KeyRefused]: "Nocturne refused a key",
  [NotificationLabel.KeyRefusedSubtitle]:
    "An app or a device sent a key that is wrong, revoked or expired. Its data does not arrive. Set a correct key in the app.",
  [NotificationLabel.Dismiss]: "Dismiss",
  [NotificationLabel.Acknowledge]: "Acknowledge",
  [NotificationLabel.MuteForMe]: "Mute for me",
  [NotificationLabel.Accept]: "Accept",
  [NotificationLabel.ManageKeys]: "Manage keys",
  [NotificationLabel.ApiKeyInRecords]: "Replace an API key",
  [NotificationLabel.ApiKeyInRecordsSubtitle]:
    "An API key was in the text of old records. Nocturne removed it there. Make a new key and delete the old one.",
  [NotificationLabel.ApiKeyInRecordsMemberSubtitle]:
    "The API key of a member was in the text of old records. Nocturne removed it there. Tell the member to make a new key and delete the old one.",
  [NotificationLabel.ApiKeyInRecordsFullAccessSubtitle]:
    "An API key was in the text of old records. Nocturne removed it there. Make a new key and delete the old one. An API token made or read with the old key still works after that, so check the API tokens in Connections too.",
  [NotificationLabel.ApiKeyInRecordsMemberFullAccessSubtitle]:
    "The API key of a member was in the text of old records. Nocturne removed it there. Tell the member to make a new key and delete the old one. An API token made or read with the old key still works after that, so the member must check the API tokens in Connections too.",
  [NotificationLabel.RotateApiKey]: "Rotate your API key",
  [NotificationLabel.RotateApiKeySubtitle]:
    "Your API key has full access. Create a key for each device, and give each key only the access that it needs.",
  [NotificationLabel.MembershipApproved]: "Your membership request was approved",
  [NotificationLabel.MembershipDenied]: "Your membership request was denied",
  [NotificationLabel.DeclaredZoneChangedSubtitle]:
    "Your connected account now reports a different timezone, so a matching entry was added to your timezone timeline. You can review or edit it in settings.",
  [NotificationLabel.MembershipRequested]: "You have a membership request",
  [NotificationLabel.MealMatchSuggested]: "Confirm a meal",
  [NotificationLabel.MealMatchSuggestedSubtitle]: "Via MyFitnessPal",
  [NotificationLabel.AlertResolvedAfterSubtitle]: "Resolved",
  [NotificationLabel.EditAlert]: "Edit this alert",
  [NotificationLabel.OpenTeam]: "Open the team",
});

type Metadata = InAppNotificationDto["metadata"];

/**
 * What a label is worded with. The reader's format is given rather than read from the preferences
 * (`chartFormat`), because the browser extension words labels in a service worker, where the
 * preference store cannot load.
 */
interface LabelValues {
  metadata: Metadata;
  format: ChartFormat;
}

function mealMatchText({ metadata, format }: LabelValues): string | undefined {
  const food = metadataText(metadata, "foodName");
  const mills = metadataNumber(metadata, "carbIntakeMills");
  if (!food || mills === undefined) return undefined;

  const day = toDayString(mills);
  const at = formatClockTime(mills, format);
  const today = parseDate(toDayString());
  if (day === today.toString()) return `Confirm you ate "${food}" at ${at}`;
  if (day === today.subtract({ days: 1 }).toString())
    return `Confirm you ate "${food}" yesterday at ${at}`;
  const date = new Date(mills).toLocaleDateString(format.locale, {
    month: "short",
    day: "numeric",
  });
  return `Confirm you ate "${food}" on ${date} at ${at}`;
}

const refusedKeyTexts = (label: string | undefined): Record<RefusedKeyKind, string> => ({
  [RefusedKeyKind.UnknownKey]: "unknown key",
  [RefusedKeyKind.RevokedKey]: label ? `revoked key ${label}` : "revoked key",
  [RefusedKeyKind.ExpiredKey]: label ? `expired key ${label}` : "expired key",
  [RefusedKeyKind.RevokedAppConnection]: label
    ? `revoked app connection ${label}`
    : "revoked app connection",
  [RefusedKeyKind.ExpiredAppConnection]: label
    ? `expired app connection ${label}`
    : "expired app connection",
  [RefusedKeyKind.PausedMemberKey]: label
    ? `key ${label} of a paused member`
    : "key of a paused member",
  [RefusedKeyKind.PausedMemberAppConnection]: label
    ? `app connection ${label} of a paused member`
    : "app connection of a paused member",
});

function refusedKeyLine(line: Metadata, locale: string | undefined): string | undefined {
  const plural = pluralFor(locale);
  const count = metadataNumber(line, "count");
  const kind = metadataText(line, "key");
  if (count === undefined || !isStringEnumMember(RefusedKeyKind, kind)) return undefined;
  const key = refusedKeyTexts(metadataText(line, "label"))[kind];
  const sender = [metadataText(line, "address"), metadataText(line, "app"), key]
    .filter(Boolean)
    .join(", ");
  // The sender's words stay out of the plural message, whose "#" stands for the number.
  return `${plural(count, ["Refused # time:", "Refused # times:"])} ${sender}`;
}

/** The total and then one line for each sender, the latest first. */
function refusedKeysText({ metadata, format }: LabelValues): string | undefined {
  const plural = pluralFor(format.locale);
  const count = metadataNumber(metadata, "refusedCount");
  const lines = metadata?.["refusedKeys"];
  if (count === undefined || !Array.isArray(lines)) return undefined;
  const total =
    metadata?.["refusedOnlyPausedMembers"] === true
      ? plural(count, [
          "Nocturne refused # request with the key of a paused member. A new key does not help.",
          "Nocturne refused # requests with the key of a paused member. A new key does not help.",
        ])
      : metadata?.["refusedPausedMember"] === true
        ? plural(count, [
            "Nocturne refused # request, because the key was wrong, revoked or expired, or the member is paused. Set a correct key in the app. A new key does not help a paused member.",
            "Nocturne refused # requests, because the key was wrong, revoked or expired, or the member is paused. Set a correct key in the app. A new key does not help a paused member.",
          ])
        : plural(count, [
            "Nocturne refused # request, because the key was wrong, revoked or expired. Set a correct key in the app.",
            "Nocturne refused # requests, because the key was wrong, revoked or expired. Set a correct key in the app.",
          ]);
  return [total, ...lines.map((line) => refusedKeyLine(line, format.locale))]
    .filter(Boolean)
    .join("\n");
}

/**
 * The text of a label that is worded with values from the notification's metadata, or undefined
 * when the label takes none or a value is missing.
 */
function labelTextWithValues(label: string, values: LabelValues): string | undefined {
  const { metadata, format } = values;
  switch (label) {
    case NotificationLabel.UpdateAvailable: {
      const version = metadataText(metadata, "Version");
      return version && `Nocturne ${version} is available`;
    }
    case NotificationLabel.ReleaseInstalled: {
      const version = metadataText(metadata, "Version");
      return version && `Nocturne is now on version ${version}`;
    }
    case NotificationLabel.TeamRenamed: {
      const from = metadataText(metadata, "oldName");
      const to = metadataText(metadata, "newName");
      return from && to && `The team ${from} is now named ${to}.`;
    }
    case NotificationLabel.MembershipRequested: {
      const requester = metadataText(metadata, "requesterName");
      return requester && `Membership request from ${requester}`;
    }
    case NotificationLabel.ApiKeyInRecordsSubtitle: {
      const key = metadataText(metadata, "keyName");
      return (
        key &&
        `The API key ${key} was in the text of old records. Nocturne removed it there. Make a new key and delete this one.`
      );
    }
    case NotificationLabel.ApiKeyInRecordsMemberSubtitle: {
      const key = metadataText(metadata, "keyName");
      return (
        key &&
        `The API key ${key} of a member was in the text of old records. Nocturne removed it there. Tell the member to make a new key and delete this one.`
      );
    }
    case NotificationLabel.ApiKeyInRecordsFullAccessSubtitle: {
      const key = metadataText(metadata, "keyName");
      return (
        key &&
        `The API key ${key} was in the text of old records. Nocturne removed it there. Make a new key and delete this one. An API token made or read with this key still works after that, so check the API tokens in Connections too.`
      );
    }
    case NotificationLabel.ApiKeyInRecordsMemberFullAccessSubtitle: {
      const key = metadataText(metadata, "keyName");
      return (
        key &&
        `The API key ${key} of a member was in the text of old records. Nocturne removed it there. Tell the member to make a new key and delete this one. An API token made or read with this key still works after that, so the member must check the API tokens in Connections too.`
      );
    }
    case NotificationLabel.MealMatchSuggested:
      return mealMatchText(values);
    case NotificationLabel.KeyRefusedSubtitle:
      return refusedKeysText(values);
    case NotificationLabel.MealMatchSuggestedSubtitle: {
      const meal = metadataText(metadata, "mealName");
      if (!meal) return undefined;
      const grams = metadataNumber(metadata, "foodEntryCarbs");
      if (grams === undefined) return `${meal} · carbs unknown · via MyFitnessPal`;
      const carbs = grams.toLocaleString(format.locale, { maximumFractionDigits: 0 });
      return `${meal} · ${carbs}g carbs · via MyFitnessPal`;
    }
    case NotificationLabel.ConnectorSignInNeeded: {
      const connector = metadataText(metadata, "connectorName");
      return connector && `${connector} needs your action to sign in`;
    }
    case NotificationLabel.AlertResolvedAfterSubtitle: {
      const minutes = metadataNumber(metadata, "resolvedAfterMinutes");
      return minutes === undefined
        ? undefined
        : `Resolved after ${minutes.toLocaleString(format.locale)} min`;
    }
    case NotificationLabel.DosesUnread: {
      const count = metadataNumber(metadata, "unreadCount");
      const connector = metadataText(metadata, "connectorName");
      if (count === undefined || !connector) return undefined;
      return `Doses from ${connector} that Nocturne could not read: ${count.toLocaleString(format.locale)}`;
    }
    case NotificationLabel.BasalProgramUnreadSubtitle: {
      const connector = metadataText(metadata, "connectorName");
      const program = metadataText(metadata, "basalProgramName");
      if (!connector || !program) return undefined;
      return metadataText(metadata, "keepsEarlierVersion") === "true"
        ? `Nocturne could not read a rate in the active basal program "${program}" from ${connector}. It uses the last version that it could read, and the pump possibly runs other rates.`
        : `Nocturne could not read a rate in the active basal program "${program}" from ${connector}, and it has no earlier version. There is no basal rate for this program.`;
    }
    default:
      return undefined;
  }
}

const checkSettings = () => "Open the rule, check its settings, and save it.";

/** What to do about a notice of an alert rule, for a reader who can change the rule. */
const ruleInstructions = (): Readonly<Record<string, string>> => ({
  [NotificationLabel.AlertUnevaluableSubtitle]: checkSettings(),
  [NotificationLabel.AlertPartlyUnevaluableSubtitle]: checkSettings(),
  [NotificationLabel.AlertRepeatUnevaluableSubtitle]: checkSettings(),
  [NotificationLabel.AlertNoLevelZeroChannelSubtitle]: "Open the rule and check its channels.",
  [NotificationLabel.AlertHeldSubtitle]: "Open the rule to see the cause.",
  [NotificationLabel.AlertOpenExerciseSubtitle]:
    "Open the rule to set the end. You must have the treatments.readwrite permission.",
  [NotificationLabel.AlertOpenExerciseSilentSubtitle]:
    "Open the rule to set the end. You must have the treatments.readwrite permission.",
  [NotificationLabel.AlertOpenPumpConnectionSubtitle]:
    "Open the rule to set the end. You must have the devices.readwrite permission.",
  [NotificationLabel.AlertOpenPumpConnectionSilentSubtitle]:
    "Open the rule to set the end. You must have the devices.readwrite permission.",
  [NotificationLabel.AlertForecastOffSubtitle]: "Open the rule to see which setting.",
});

function ruleInstruction(label: string, granted: readonly string[]): string | undefined {
  if (!canChangeAlertRules(granted)) return undefined;
  if (
    label === NotificationLabel.AlertForecastOffSubtitle &&
    !satisfiesScope(granted, "therapy.readwrite")
  ) {
    return undefined;
  }
  const instructions = ruleInstructions();
  return Object.hasOwn(instructions, label) ? instructions[label] : undefined;
}

/**
 * Resolve a notification title/subtitle/action label, mapping known i18n keys to human text and
 * passing through anything already human-readable. A notice about an alert rule also says what to
 * do when the reader's `granted` scopes let them do it; unknown scopes read as none. A label that
 * is worded with values has its general text without them.
 */
export function resolveNotificationLabel(
  value: string | undefined | null,
  granted: readonly string[] = [],
  values?: LabelValues
): string {
  if (!value) return "";
  const texts: Readonly<Record<string, string>> = labelTexts();
  if (!Object.hasOwn(texts, value)) return value;
  const text = (values && labelTextWithValues(value, values)) ?? texts[value] ?? value;
  const instruction = ruleInstruction(value, granted);
  return instruction ? `${text} ${instruction}` : text;
}

/**
 * Whether the notification comes from outside Nocturne: its title, body and link label are the
 * sender's own text.
 */
export function isExternalNotice(notification: InAppNotificationDto): boolean {
  return (
    notification.type === InAppNotificationType.ExternalOperator ||
    notification.type === InAppNotificationType.ExternalApp
  );
}

/**
 * Whether the title is text a person wrote, the name of an alert rule or what a sender outside
 * Nocturne sent: shown as written even when it looks like a label.
 */
function titleIsAPersonsWords(notification: InAppNotificationDto): boolean {
  return (
    isExternalNotice(notification) ||
    notification.type === InAppNotificationType.AlertFiring ||
    notification.type === InAppNotificationType.AlertUnevaluable ||
    notification.type === InAppNotificationType.AlertHeld
  );
}

/** As {@link titleIsAPersonsWords}, for the subtitle: a request to join has the requester's message. */
function subtitleIsAPersonsWords(notification: InAppNotificationDto): boolean {
  return (
    isExternalNotice(notification) ||
    notification.type === InAppNotificationType.MembershipRequested
  );
}

/** The title a reader sees, with its values in the reader's `format`. */
export function notificationTitle(notification: InAppNotificationDto, format: ChartFormat): string {
  const title = titleIsAPersonsWords(notification)
    ? notification.title
    : resolveNotificationLabel(notification.title, [], {
        metadata: notification.metadata,
        format,
      });
  return title || "Notification";
}

/**
 * The subtitle a reader with the `granted` scopes sees, as {@link resolveNotificationLabel} takes
 * them.
 */
export function notificationSubtitle(
  notification: InAppNotificationDto,
  format: ChartFormat,
  granted?: readonly string[]
): string {
  if (subtitleIsAPersonsWords(notification)) return notification.subtitle ?? "";
  return resolveNotificationLabel(notification.subtitle, granted, {
    metadata: notification.metadata,
    format,
  });
}

/** The label of an action's button. The link of a notice from outside has its sender's own words. */
export function notificationActionLabel(
  notification: InAppNotificationDto,
  action: NotificationActionDto
): string {
  return isExternalNotice(notification) && action.actionId === NotificationActionId.Navigate
    ? (action.label ?? "")
    : resolveNotificationLabel(action.label);
}
