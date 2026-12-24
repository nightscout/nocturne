import { ChannelType, RelayFallbackReason, RelayHold } from "@nocturne/api-client";
import { formatDayTime, formatList } from "#lib/utils/formatting.js";
import { channelLabel } from "./channelText.svelte";
import { isChannelKind } from "./channelMeta";

/** Why Nocturne Relay does not send alerts now, as one sentence. */
export function relayHoldText(hold: string | undefined, since: string | undefined): string {
  switch (hold) {
    case RelayHold.NotReachable:
      return since
        ? `Nocturne Relay stopped at ${formatDayTime(since)}.`
        : "Nocturne Relay cannot be reached.";
    case RelayHold.SendsFailing:
      return "The last 3 sends through Nocturne Relay failed.";
    case RelayHold.TransportFailing:
      return "Nocturne Relay cannot deliver to this chat service now.";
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

/** Why an alert went to a fallback channel, as one sentence. */
export function relayFallbackReasonText(reason: string | undefined): string | null {
  switch (reason) {
    case RelayFallbackReason.NotConnected:
      return "This server was not connected to Nocturne Relay.";
    case RelayFallbackReason.KeyRefused:
      return "Nocturne Relay did not accept the key of this server.";
    case RelayFallbackReason.NoPlanToken:
      return "This server had no current Nocturne Relay plan.";
    case RelayFallbackReason.PlanEnded:
      return "The Nocturne Relay plan of this server had ended.";
    case RelayFallbackReason.NotReachable:
      return "Nocturne Relay could not be reached.";
    case RelayFallbackReason.SendsFailing:
      return "The last 3 sends through Nocturne Relay failed.";
    case RelayFallbackReason.TransportFailing:
      return "Nocturne Relay could not deliver to the chat service.";
    case RelayFallbackReason.NoStatus:
      return "No status came back in 60 seconds.";
    case RelayFallbackReason.NoReport:
      return "No status came back in 5 minutes.";
    case RelayFallbackReason.SendFailed:
      return "The send failed.";
    default:
      return null;
  }
}

/** Which fallback channel did not take a message, and what to do about it. */
export function fallbackFailedText(
  channel: string | undefined,
  destination: string | undefined
): string {
  const type = Object.values(ChannelType).find((t) => t === channel);
  const name = isChannelKind(type) ? channelLabel(type) : "A channel";
  return destination
    ? `${name} (${destination}) did not get a message about Nocturne Relay. An alert would not arrive there either. Correct the channel in the alert settings.`
    : `${name} did not get a message about Nocturne Relay. An alert would not arrive there either. Correct the channel in the alert settings.`;
}

/** Where alerts go while Nocturne Relay does not send them, from the kinds of fallback channel. */
export function relayFallbackText(channels: readonly unknown[] | undefined): string {
  const names = (channels ?? []).filter(isChannelKind).map((c) => channelLabel(c));
  return names.length > 0
    ? `Alerts go to these channels: ${formatList(names)}.`
    : "No other channel gets alerts. Set fallback channels in the alert settings.";
}
