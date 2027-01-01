import { createPostgresState } from "@chat-adapter/state-pg";
import type pg from "pg";
import { createChatLogger } from "./chat-logger.js";

/**
 * Every Postgres state the bot builds comes from here, so the live bot and its upkeep share the
 * state's options. The source is a URL, which gives the state its own pool, or a pool the caller
 * owns and ends.
 */
export function createBotState(source: string | pg.Pool) {
  const logger = createChatLogger("state");
  return typeof source === "string"
    ? createPostgresState({ url: source, logger })
    : createPostgresState({ client: source, logger });
}
