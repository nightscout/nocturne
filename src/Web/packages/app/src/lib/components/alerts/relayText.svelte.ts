import { RelayHold } from "@nocturne/api-client";
import { formatDayTime, formatList } from "#lib/utils/formatting.js";
import { channelLabel } from "./channelText.svelte";
import { isChannelKind } from "./channelMeta";

/** Why Nocturne Relay does not send alerts now, as one sentence. */
export function relayHoldText(hold: string | undefined, since: string | undefined): string {
  switch (hold) {
    case RelayHold.NotReachable:
      return since
        ? `Nocturne Relay is not reachable since ${formatDayTime(since)}.`
        : "Nocturne Relay is not reachable.";
    case RelayHold.SendsFailing:
      return "The last 3 sends through Nocturne Relay failed.";
    case RelayHold.PlanEnded:
      return "The Nocturne Relay plan of this server has ended.";
    case RelayHold.NoPlanToken:
      return "This server has no current Nocturne Relay plan.";
    case RelayHold.KeyRefused:
      return "Nocturne Relay does not accept the key of this server.";
    case RelayHold.NotConnected:
      return "This server is not connected to Nocturne Relay.";
    default:
      return "Nocturne Relay does not send alerts now.";
  }
}

/** Where alerts go while Nocturne Relay does not send them, from the kinds of fallback channel. */
export function relayFallbackText(channels: readonly unknown[] | undefined): string {
  const names = (channels ?? []).filter(isChannelKind).map((c) => channelLabel(c));
  return names.length > 0
    ? `Alerts go to these channels: ${formatList(names)}.`
    : "No other channel gets alerts. Set fallback channels in the alert settings.";
}
