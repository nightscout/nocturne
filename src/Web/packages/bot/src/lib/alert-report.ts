/**
 * The waits between the tries to record an alert's outcome. An alert whose outcome the API does not
 * know goes out again on its fallback: an urgent or low one through the relay after 60 seconds
 * (`RelayDeliveryWatch.Bound`), any other after 5 minutes (`ChatBotProvider.ReportBound`). So the
 * tries are close together up to the first, and end before the second.
 */
export const REPORT_RETRY_DELAYS_MS = [
  1_000, 2_000, 5_000, 8_000, 8_000, 8_000, 8_000, 8_000, 30_000, 60_000, 60_000,
];

/** How long one try may take, so that a call that hangs does not take the place of the next ones. */
export const REPORT_TRY_BOUND_MS = 8_000;

/** API answers a retry cannot change. An auth refusal can pass with a deploy, so it is retried. */
const REFUSALS = new Set([400, 404, 409, 410, 422]);

export function isRefusal(error: unknown): boolean {
  const status =
    typeof error === "object" && error !== null && "status" in error ? error.status : undefined;
  return typeof status === "number" && REFUSALS.has(status);
}

/** One try to record an alert's outcome. */
export type OutcomeReport = () => Promise<void>;

async function tryOnce(report: OutcomeReport): Promise<void> {
  let timer: ReturnType<typeof setTimeout> | undefined;
  const bound = new Promise<never>((_, reject) => {
    timer = setTimeout(
      () => reject(new Error("The API did not answer in time")),
      REPORT_TRY_BOUND_MS
    );
  });
  try {
    await Promise.race([report(), bound]);
  } finally {
    clearTimeout(timer);
  }
}

/**
 * Records an alert's outcome, tried again after an error that can pass. Rejects with the last
 * error.
 */
export async function reportOutcome(report: OutcomeReport): Promise<void> {
  for (const delay of REPORT_RETRY_DELAYS_MS) {
    try {
      return await tryOnce(report);
    } catch (error) {
      if (isRefusal(error)) throw error;
    }
    await new Promise((resolve) => setTimeout(resolve, delay));
  }
  await tryOnce(report);
}
