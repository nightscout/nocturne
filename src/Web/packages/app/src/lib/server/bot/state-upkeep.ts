import { purgeThreadHistory } from "@nocturne/bot/thread-history";
import { sweepExpiredState } from "@nocturne/bot/state-sweep";
import { botPostgresUrl } from "./state-url";

export const BOT_STATE_SWEEP_INTERVAL_MS = 10 * 60_000;

/**
 * Keeps the bot's state tables small: deletes the thread history the bot no longer keeps, then
 * deletes expired rows now and on every {@link BOT_STATE_SWEEP_INTERVAL_MS}. Each step fails by
 * itself when its connection stalls, so a failed one is logged and the next run goes on schedule. A
 * run still going at a tick makes that tick a no-op, so one upkeep connection is open at most. The
 * timer never holds the process open; the returned function stops it.
 */
export function startBotStateUpkeep(): () => void {
  const url = botPostgresUrl();
  if (!url) return () => {};

  let running = false;
  const attempt = async (step: (url: string) => Promise<void>, failure: string) => {
    try {
      await step(url);
    } catch (err) {
      console.warn(failure, err);
    }
  };
  const upkeep = async (withPurge: boolean) => {
    if (running) return;
    running = true;
    try {
      if (withPurge)
        await attempt(purgeThreadHistory, "[bot] could not delete the kept thread history:");
      await attempt(sweepExpiredState, "[bot] could not delete the expired bot state:");
    } finally {
      running = false;
    }
  };

  void upkeep(true);
  const timer = setInterval(() => void upkeep(false), BOT_STATE_SWEEP_INTERVAL_MS);
  timer.unref();
  return () => clearInterval(timer);
}
