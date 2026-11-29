import { createBotState } from "./bot-state.js";

/**
 * Every state-pg table that holds rows with an expiry. state-pg deletes an expired row only when
 * its own key is read again, so a key written once stays: the SDK's per-message dedupe keys, the
 * WhatsApp window's records, and the Telegram adapter's `telegram:incoming-media-group:*` album
 * buffer, whose rows carry message text. `chat_state_subscriptions` has no expiry column.
 */
const EXPIRING_TABLES = ["chat_state_cache", "chat_state_lists", "chat_state_locks", "chat_state_queues"] as const;

/**
 * Deletes the rows of the bot's state whose expiry has passed. A row with no expiry, or one not
 * yet due, is left alone. It opens one connection for the sweep, as `purgeThreadHistory` does.
 */
export async function sweepExpiredState(postgresUrl: string): Promise<void> {
  const state = createBotState(postgresUrl);
  await state.connect();
  try {
    for (const table of EXPIRING_TABLES) {
      await state.getClient().query(`DELETE FROM ${table} WHERE expires_at IS NOT NULL AND expires_at <= now()`);
    }
  } finally {
    await state.disconnect();
  }
}
