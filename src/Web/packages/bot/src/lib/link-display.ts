import type { SlashCommandEvent } from "chat";
import { createLogger } from "./logger.js";
import { UNKNOWN_DISPLAY, readerDisplay, type ReaderDisplay } from "./reader-display.js";
import { getApi, type ResolvedLink } from "./request-context.js";

const logger = createLogger();

type CommandOrigin = Pick<SlashCommandEvent, "adapter" | "channelId" | "user">;

/**
 * How the linked member who sent a command reads glucose and times. Never throws: the answer goes
 * out with {@link UNKNOWN_DISPLAY} instead.
 */
export function linkDisplay(link: ResolvedLink, event: CommandOrigin): Promise<ReaderDisplay> {
  return readDisplay(link, event, () => false);
}

/**
 * As {@link linkDisplay}, but in a group, where everyone reads the answer, it is the site's.
 *
 * The adapter is asked, because the SDK leaves `isDM` false on the channel of every command.
 */
export function audienceDisplay(link: ResolvedLink, event: CommandOrigin): Promise<ReaderDisplay> {
  return readDisplay(link, event, () => event.adapter.isDM?.(event.channelId) === false);
}

async function readDisplay(
  link: ResolvedLink,
  event: CommandOrigin,
  forGroup: () => boolean
): Promise<ReaderDisplay> {
  try {
    return readerDisplay(
      await getApi().directory.getLinkDisplay(
        link.id,
        event.adapter.name,
        event.user.userId,
        forGroup()
      )
    );
  } catch (err) {
    logger.error("Could not read how a linked member reads glucose and times:", err);
    return UNKNOWN_DISPLAY;
  }
}
