import { drainDeliveries } from "./bot/in-flight-deliveries";

/**
 * How long the stop waits for chat deliveries in flight. The web container has
 * no stop grace period of its own in the Compose bundles, so Docker's 10 s
 * default is the shortest: this and {@link EXIT_DEADLINE_MS} end inside it.
 */
export const DRAIN_WAIT_MS = 5_000;

/**
 * The latest the process exits after a stop signal, with room for Docker's kill
 * at 10 s.
 */
export const EXIT_DEADLINE_MS = 9_000;

interface Signals {
  on(signal: "SIGTERM" | "SIGINT", listener: () => void): unknown;
}

let telemetryShutdown: (() => Promise<void>) | undefined;
let stopping: Promise<void> | undefined;

/**
 * Sets what the stop runs after the deliveries are recorded, to flush
 * telemetry.
 */
export function setTelemetryShutdown(shutdown: () => Promise<void>): void {
  telemetryShutdown = shutdown;
}

/**
 * The one stop: records the chat deliveries still in flight once the drain's
 * wait has passed, shuts telemetry down, and exits. The first call runs it;
 * later calls (a second signal) get the same run.
 */
export function stopServer(
  exit: (code: number) => void = process.exit
): Promise<void> {
  return (stopping ??= (async () => {
    const deadline = new Promise<void>((resolve) =>
      setTimeout(resolve, EXIT_DEADLINE_MS).unref()
    );
    const stop = (async () => {
      await drainDeliveries(DRAIN_WAIT_MS);
      await telemetryShutdown?.();
    })().catch((err: unknown) =>
      console.error("[shutdown] could not stop cleanly:", err)
    );
    await Promise.race([stop, deadline]);
    exit(0);
  })());
}

/**
 * Starts {@link stopServer} on SIGTERM and SIGINT. adapter-node closes the
 * listening socket on the same signals but only emits its own shutdown event
 * once every connection has ended, which a long-lived one can hold past the
 * container's grace period, so the stop does not wait for it.
 */
export function registerStopSignals(
  signals: Signals = process,
  exit: (code: number) => void = process.exit
): void {
  for (const signal of ["SIGTERM", "SIGINT"] as const) {
    signals.on(signal, () => void stopServer(exit));
  }
}
