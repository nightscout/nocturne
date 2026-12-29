import { RelayNoticeKind } from "@nocturne/api-client";
import { clockTime, type ReaderClock } from "../lib/reader-display.js";
import { withoutMentions } from "../lib/mentions.js";
import type { ChatRelayNoticeDispatch } from "../types.js";

/**
 * "Dec 25, 3:01 AM, New York time": with its date, since a notice can be sent long after the relay
 * stopped. In UTC for a site with no time zone or one this server does not know.
 */
export function siteTime(at: string, clock: ReaderClock): string {
  const day = (zone: string) =>
    new Intl.DateTimeFormat("en-US", { month: "short", day: "numeric", timeZone: zone }).format(
      new Date(at)
    );
  const time = clockTime(at, clock, { sentAt: new Date(at), locale: "en-US" });
  try {
    return `${day(clock.timeZone ?? "UTC")}, ${time}`;
  } catch {
    return `${day("UTC")}, ${time}`;
  }
}

/**
 * The text of a relay notice. It names the site and the time and no cause, since it can go to a
 * group of people who do not manage the server.
 */
export function relayNoticeText({
  kind,
  site,
  since,
  clock,
}: Pick<ChatRelayNoticeDispatch, "kind" | "site" | "since" | "clock">): string {
  const name = withoutMentions(site);
  return kind === RelayNoticeKind.RelayRestored
    ? `${name}: Nocturne Relay sends alerts again. Alerts come through their usual channels.`
    : `${name}: Nocturne Relay has not sent alerts since ${siteTime(since, clock)}. ` +
        "Alerts now come through the fallback channels, and this is one of them. " +
        "Open Nocturne to see the cause.";
}
