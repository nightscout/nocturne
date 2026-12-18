import { AsyncLocalStorage } from "node:async_hooks";

const scope = new AsyncLocalStorage<true>();

/**
 * Marks the sends made in `run` as an alert's. Nocturne Relay sends alerts ahead of everything else
 * and outside the daily cap on other messages, so only an alert delivery may say a send is one.
 */
export function withAlertSend<T>(run: () => T): T {
  return scope.run(true, run);
}

export function isAlertSend(): boolean {
  return scope.getStore() === true;
}
