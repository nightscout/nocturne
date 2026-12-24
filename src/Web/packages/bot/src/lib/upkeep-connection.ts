import pg from "pg";
import { createBotState } from "./bot-state.js";
import { createLogger } from "./logger.js";

export interface UpkeepTimeouts {
  connectMs: number;
  statementMs: number;
}

/**
 * The limits on an upkeep connection: how long it may take to open, and how long each statement on
 * it may run. The app runs upkeep every `BOT_STATE_SWEEP_INTERVAL_MS`, and both limits are well
 * under it. The statement limit is per statement, so a run of many statements can outlast one
 * interval; a connection that stalls is closed by the limit, and the app's `running` flag keeps one
 * upkeep connection open at a time. Only upkeep uses them: the live bot state keeps its own pool.
 */
export const UPKEEP_TIMEOUTS: UpkeepTimeouts = { connectMs: 30_000, statementMs: 2 * 60_000 };

/**
 * Opens one connection to the bot's state database, creates the state tables if they are missing,
 * runs `run` on it and closes it, whether `run` returns or throws. The server cancels a statement
 * past the limit; the client gives up at the same point, so a server that never answers ends the
 * call too. It is the one upkeep connection that `sweepExpiredState` and `purgeThreadHistory` use.
 */
export async function withUpkeepConnection<T>(
  postgresUrl: string,
  run: (client: pg.Pool) => Promise<T>,
  timeouts: UpkeepTimeouts = UPKEEP_TIMEOUTS
): Promise<T> {
  const pool = new pg.Pool({
    connectionString: postgresUrl,
    max: 1,
    connectionTimeoutMillis: timeouts.connectMs,
    statement_timeout: timeouts.statementMs,
    query_timeout: timeouts.statementMs,
  });
  // An idle client that drops emits `error` on the pool, which throws in the process with no listener.
  pool.on("error", (error) =>
    createLogger().warn("The bot state upkeep connection failed while idle", { error })
  );
  try {
    await createBotState(pool).connect();
    return await run(pool);
  } finally {
    await pool.end();
  }
}
