import { createPostgresState } from "@chat-adapter/state-pg";

/** Every Postgres state the bot builds comes from here, so the bot and the history purge share its options. */
export function createBotState(postgresUrl: string) {
  return createPostgresState({ url: postgresUrl });
}
