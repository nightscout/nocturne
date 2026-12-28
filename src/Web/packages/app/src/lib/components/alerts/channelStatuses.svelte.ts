import { getChannelStatuses } from "#lib/api/generated/systems.generated.remote.js";
import { refreshOnVisible } from "#lib/utils/refresh-on-return.svelte.js";

/** How often the bot reports to the server. */
const HEARTBEAT_MS = 60_000;

/**
 * What the server says of each kind of channel, read again while the page is open: the bot can stop
 * or come back, and a server that has just started does not know yet.
 *
 * Call during component initialization.
 */
export function liveChannelStatuses(): ReturnType<typeof getChannelStatuses> {
  const query = getChannelStatuses();
  refreshOnVisible(() => void query.refresh(), HEARTBEAT_MS);
  return query;
}
