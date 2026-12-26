import { RelayNoticeKind } from "@nocturne/api-client";
import { clockTime } from "../lib/reader-display.js";
import type { ChatRelayNoticeDispatch } from "../types.js";

/**
 * "Dec 25, 3:01 AM, New York time": with its date, since a notice can be sent long after the relay
 * stopped. In UTC for a site with no time zone or one this server does not know.
 */
export function siteTime(at: string, timeZone: string | undefined): string {
  const day = (zone: string) =>
    new Intl.DateTimeFormat("en-US", { month: "short", day: "numeric", timeZone: zone }).format(
      new Date(at)
    );
  const time = clockTime(at, { timeZone }, { sentAt: new Date(at), locale: "en-US" });
  try {
    return `${day(timeZone ?? "UTC")}, ${time}`;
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
  timeZone,
}: Pick<ChatRelayNoticeDispatch, "kind" | "site" | "since" | "timeZone">): string {
  return kind === RelayNoticeKind.RelayRestored
    ? `${site}: Nocturne Relay sends alerts again. Alerts come through their usual channels.`
    : `${site}: Nocturne Relay has not sent alerts since ${siteTime(since, timeZone)}. ` +
        "Alerts now come through the fallback channels, and this is one of them. " +
        "Open Nocturne to see the cause.";
}
