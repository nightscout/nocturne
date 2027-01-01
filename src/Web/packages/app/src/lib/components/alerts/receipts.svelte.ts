import {
  AlertActorKind,
  AlertTimelineEntryKind,
  AlertUndeliveredReason,
  type AlertReceiptResponse,
  type AlertTimelineEntryResponse,
} from "@nocturne/api-client";
import { deviceKindLabel } from "#lib/utils/device-kind-labels.js";
import { formatClock, formatDayTime, formatList } from "#lib/utils/formatting.js";

/** How an alarm's receipts and timeline name who did something, from the name the server gives. */
export function actorName(
  kind: AlertActorKind | undefined,
  name: string | null | undefined
): string {
  switch (kind) {
    case AlertActorKind.PublicLink:
      return "Public link";
    case AlertActorKind.Guest:
      return `${name || "Guest"} (guest link)`;
    case AlertActorKind.Clock:
      // @wc-include
      return `${name || "Clock"} (clock)`;
    case AlertActorKind.Screen:
      // @wc-include
      return `${name || "TV"} (screen)`;
    case AlertActorKind.App:
      return name ? `${name} (app)` : "An app";
    case AlertActorKind.Credential:
      return name ? `${name} (access key)` : "An access key";
    case AlertActorKind.NightscoutClient:
      return "A Nightscout client";
    case AlertActorKind.System:
      return "Nocturne";
    default:
      return name || "A member";
  }
}

/** How one receipt names who saw the alarm. */
export function receiptActor(receipt: AlertReceiptResponse): string {
  return actorName(receipt.actorKind, receipt.actorLabel);
}

/** "Seen by Public link and Grandma (guest link)", or null when nobody has. */
export function seenBy(receipts: AlertReceiptResponse[] | undefined): string | null {
  if (!receipts?.length) return null;
  return `Seen by ${formatList(receipts.map(receiptActor))}`;
}

type Moment = Date | string | number | null | undefined;

function localDay(moment: Moment): string | null {
  if (moment == null) return null;
  const d = moment instanceof Date ? moment : new Date(moment);
  return Number.isNaN(d.getTime()) ? null : d.toDateString();
}

/**
 * How an alarm's timeline writes a time: the time of day alone while the alarm stays in one day and
 * the time falls on it, else with the date too.
 */
export function timelineTimeFormat(startedAt: Moment, endedAt: Moment): (moment: Moment) => string {
  const startDay = localDay(startedAt);
  const oneDay = startDay !== null && (endedAt == null || localDay(endedAt) === startDay);
  return (moment) =>
    oneDay && localDay(moment) === startDay
      ? formatClock(moment)
      : formatDayTime(moment ?? undefined);
}

/** One entry of an alarm's timeline as a sentence: what was done, and who did it. */
export function timelineEntryText(
  entry: AlertTimelineEntryResponse,
  formatTime: (moment: Moment) => string = formatClock
): string {
  const actor = actorName(entry.actorKind, entry.actorName);
  const until = formatTime(entry.snoozedUntil);
  switch (entry.kind) {
    case AlertTimelineEntryKind.Snoozed:
      return `Snoozed by ${actor} until ${until}`;
    case AlertTimelineEntryKind.SnoozeExtended:
      return `Snooze extended by ${actor} until ${until}`;
    case AlertTimelineEntryKind.SnoozeEnded:
      return "The snooze ended. The alert was still active.";
    case AlertTimelineEntryKind.Acknowledged:
      return `Acknowledged by ${actor}`;
    case AlertTimelineEntryKind.Muted:
      return `Muted by ${actor}, for that person only`;
    case AlertTimelineEntryKind.AcknowledgementEnded:
      return "There was no data for more than 30 minutes, and the alert was still active. The acknowledgement ended.";
    case AlertTimelineEntryKind.Superseded:
      return entry.supersededBy
        ? `Silenced because "${entry.supersededBy}" was active`
        : "Silenced because an alert that replaces this one was active";
    case AlertTimelineEntryKind.SupersessionEnded:
      return "The silence ended. The alert was still active.";
    case AlertTimelineEntryKind.SupersederUnheard:
      return entry.supersededBy
        ? `Not silenced by "${entry.supersededBy}", because no channel of that alert works`
        : "Not silenced by an alert that replaces this one, because no channel of that alert works";
    case AlertTimelineEntryKind.Shown:
      if (!entry.actorName)
        return entry.soundPlayed ? "Shown on a TV, with sound" : "Shown on a TV, without sound";
      return entry.soundPlayed
        ? `Shown on ${entry.actorName}, with sound`
        : `Shown on ${entry.actorName}, without sound`;
    case AlertTimelineEntryKind.Undelivered: {
      const device = deviceKindLabel(entry.undeliveredTo ?? undefined);
      switch (entry.undeliveredReason) {
        case AlertUndeliveredReason.NotSetUp:
          return `Not delivered to a ${device}: none is set up for this alert`;
        case AlertUndeliveredReason.RateLimited:
          return `Not delivered to a ${device}: there were too many alerts in one minute`;
        default:
          return `Not delivered to a ${device}: none that can show it was connected`;
      }
    }
    default:
      if (entry.actorKind !== AlertActorKind.Screen) return `Seen by ${actor}`;
      return entry.actorName ? `Seen at ${entry.actorName}` : "Seen at a TV";
  }
}
