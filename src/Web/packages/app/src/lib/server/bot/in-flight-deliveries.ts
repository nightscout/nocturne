import type { BotApiClient, OutcomeReport } from "@nocturne/bot";

/** The error recorded for a delivery still in flight when the web app stops. */
export const STOPPED_BEFORE_CONFIRMED =
  "The web app stopped before the chat platform confirmed the message.";

/** How long recording the deliveries still in flight may take, so a slow API cannot hold the exit. */
const RECORD_BOUND_MS = 2_000;

interface InFlight {
  deliveryId: string;
  api: BotApiClient;
  settled: Promise<void>;
  /** Records the outcome, once it is known; it is then being tried until the API takes it. */
  report?: OutcomeReport;
}

const inFlight = new Set<InFlight>();

/**
 * Registers a delivery until `work` ends, however it ends. `work` must not reject, so a caller may
 * leave the returned promise running after it has answered the API. It calls `onOutcome` with
 * the report of the outcome once that is known.
 */
export function trackDelivery(
  deliveryId: string,
  api: BotApiClient,
  work: (onOutcome: (report: OutcomeReport) => void) => Promise<void>
): Promise<void> {
  const entry: InFlight = { deliveryId, api, settled: Promise.resolve() };
  inFlight.add(entry);
  entry.settled = work((report) => (entry.report = report)).finally(() => inFlight.delete(entry));
  return entry.settled;
}

function after(ms: number): { elapsed: Promise<void>; cancel: () => void } {
  let timer: ReturnType<typeof setTimeout> | undefined;
  const elapsed = new Promise<void>((resolve) => {
    timer = setTimeout(resolve, ms);
  });
  return { elapsed, cancel: () => clearTimeout(timer) };
}

/**
 * Waits up to `waitMs` for every delivery in flight to settle, then records each one still in
 * flight as failed, or as the outcome it is still reporting. A delivery whose send completes after
 * that reports itself delivered, which the API accepts over this failure.
 */
export async function drainDeliveries(waitMs: number): Promise<void> {
  const wait = after(waitMs);
  await Promise.race([Promise.all([...inFlight].map((d) => d.settled)), wait.elapsed]);
  wait.cancel();

  const record = after(RECORD_BOUND_MS);
  await Promise.race([
    Promise.all(
      [...inFlight].map(async ({ deliveryId, api, report }) => {
        try {
          if (report) await report();
          else await api.alerts.markFailed(deliveryId, { error: STOPPED_BEFORE_CONFIRMED });
        } catch (err) {
          console.error(
            `[bot] could not record the outcome of delivery ${deliveryId} on shutdown:`,
            err
          );
        }
      })
    ),
    record.elapsed,
  ]);
  record.cancel();
}
