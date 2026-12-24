import type { SlashCommandEvent } from "chat";
import { createLogger } from "./logger.js";
import { UNKNOWN_DISPLAY, readerDisplay, type ReaderDisplay } from "./reader-display.js";
import { getApi, type ResolvedLink } from "./request-context.js";

const logger = createLogger();

/**
 * How the linked member who sent a command reads glucose and times. Never throws: without it the
 * answer goes out in mg/dL and UTC, both named.
 */
export async function linkDisplay(
  link: ResolvedLink,
  event: Pick<SlashCommandEvent, "adapter" | "user">
): Promise<ReaderDisplay> {
  try {
    return readerDisplay(
      await getApi().directory.getLinkDisplay(link.id, event.adapter.name, event.user.userId)
    );
  } catch (err) {
    logger.error("Could not read how a linked member reads glucose and times:", err);
    return UNKNOWN_DISPLAY;
  }
}
