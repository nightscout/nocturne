import { purgeThreadHistory } from "@nocturne/bot/thread-history";
import { sweepExpiredState } from "@nocturne/bot/state-sweep";
import { botPostgresUrl } from "./state-url";

export const BOT_STATE_SWEEP_INTERVAL_MS = 10 * 60_000;

/**
 * Keeps the bot's state tables small: deletes the thread history the bot no longer keeps, then
 * deletes expired rows now and on every {@link BOT_STATE_SWEEP_INTERVAL_MS}. A sweep that fails or
 * runs longer than the interval is logged and the next one runs on schedule. The timer never holds
 * the process open; the returned function stops it.
 */
export function startBotStateUpkeep(): () => void {
  const url = botPostgresUrl();
  if (!url) return () => {};

  let sweeping = false;
  const sweep = async () => {
    if (sweeping) return;
    sweeping = true;
    let timer: ReturnType<typeof setTimeout> | undefined;
    const timedOut = new Promise<never>((_, reject) => {
      timer = setTimeout(() => reject(new Error("The sweep took longer than its interval")), BOT_STATE_SWEEP_INTERVAL_MS);
      timer.unref();
    });
    try {
      await Promise.race([sweepExpiredState(url), timedOut]);
    } catch (err) {
      console.warn("[bot] could not delete the expired bot state:", err);
    } finally {
      clearTimeout(timer);
      sweeping = false;
    }
  };

  void purgeThreadHistory(url)
    .catch((err: unknown) => console.warn("[bot] could not delete the kept thread history:", err))
    .then(sweep);
  const timer = setInterval(() => void sweep(), BOT_STATE_SWEEP_INTERVAL_MS);
  timer.unref();
  return () => clearInterval(timer);
}
