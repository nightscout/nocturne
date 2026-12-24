import { NotificationLabel } from "@nocturne/api-client";
import { canChangeAlertRules } from "#lib/authorization/alert-rules.js";
import { satisfiesScope } from "#lib/authorization/scopes.js";

// Some notifications are created by the backend with i18n keys for their title,
// subtitle, and action labels (the backend has no copy layer; per project
// convention strings live on the frontend). This maps those keys to human text.
// Any value not in the map is returned unchanged, so notifications that already
// carry human-readable text render as-is.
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
  [NotificationLabel.OpenConnectors]: "Open connectors",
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
    "An uploader sent a record Nocturne could not store. Most uploaders treat it as saved, so it is kept under Data Quality for you to review or export.",
  [NotificationLabel.RawMmolProfileValues]: "Some profile values look like mmol/L",
  [NotificationLabel.RawMmolProfileValuesSubtitle]:
    "Some target or ISF values look like mmol/L values stored as mg/dL. These values change insulin and alert calculations. Go to your profile settings to check and correct them.",
  [NotificationLabel.Dismiss]: "Dismiss",
  [NotificationLabel.Acknowledge]: "Acknowledge",
  [NotificationLabel.MuteForMe]: "Mute for me",
  [NotificationLabel.Accept]: "Accept",
  [NotificationLabel.ManageKeys]: "Manage keys",
  [NotificationLabel.MembershipApproved]: "Your membership request was approved",
  [NotificationLabel.MembershipDenied]: "Your membership request was denied",
  [NotificationLabel.DeclaredZoneChangedSubtitle]:
    "Your connected account now reports a different timezone, so a matching entry was added to your timezone timeline. You can review or edit it in settings.",
});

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
 * do when the reader's `granted` scopes let them do it; unknown scopes read as none.
 */
export function resolveNotificationLabel(
  value: string | undefined | null,
  granted: readonly string[] = []
): string {
  if (!value) return "";
  const texts: Readonly<Record<string, string>> = labelTexts();
  if (!Object.hasOwn(texts, value)) return value;
  const text = texts[value] ?? value;
  const instruction = ruleInstruction(value, granted);
  return instruction ? `${text} ${instruction}` : text;
}
