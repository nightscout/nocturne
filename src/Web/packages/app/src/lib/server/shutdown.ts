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
let serverClose: (() => Promise<void>) | undefined;
let stopping: Promise<void> | undefined;

/**
 * Sets what the stop runs after the deliveries are recorded, to flush
 * telemetry.
 */
export function setTelemetryShutdown(shutdown: () => Promise<void>): void {
  telemetryShutdown = shutdown;
}

/**
 * Sets how the stop closes the HTTP server and the sockets on it. It runs
 * beside the drain, and the exit waits for it up to {@link EXIT_DEADLINE_MS}.
 */
export function setServerClose(close: () => Promise<void>): void {
  serverClose = close;
}

/**
 * The one stop: closes the server while recording the chat deliveries still in
 * flight once the drain's wait has passed, then shuts telemetry down, and
 * exits. The exit comes when both have finished or at {@link EXIT_DEADLINE_MS}.
 * The first call runs it; later calls (a second signal) get the same run.
 */
export function stopServer(
  exit: (code: number) => void = process.exit
): Promise<void> {
  return (stopping ??= (async () => {
    const deadline = new Promise<void>((resolve) =>
      setTimeout(resolve, EXIT_DEADLINE_MS).unref()
    );
    const stop = (async () => {
      await Promise.all([
        drainDeliveries(DRAIN_WAIT_MS),
        serverClose?.().catch((err: unknown) =>
          console.error("[shutdown] could not close the server:", err)
        ),
      ]);
      await telemetryShutdown?.();
    })().catch((err: unknown) =>
      console.error("[shutdown] could not stop cleanly:", err)
    );
    await Promise.race([stop, deadline]);
    exit(0);
  })());
}

/**
 * Starts {@link stopServer} on SIGTERM and SIGINT. Nothing else handles them:
 * the app runs `server.js`, not adapter-node's `build/index.js`, so there is no
 * adapter handler and no `sveltekit:shutdown` event, and the server closes only
 * through {@link setServerClose}.
 */
export function registerStopSignals(
  signals: Signals = process,
  exit: (code: number) => void = process.exit
): void {
  for (const signal of ["SIGTERM", "SIGINT"] as const) {
    signals.on(signal, () => void stopServer(exit));
  }
}
