/**
 * The waits between the tries to record an alert's outcome. Together they stay under the 5 minutes after
 * which the API records a chat delivery with no report as failed (`ChatBotProvider.ReportBound`), so an
 * API that restarts still learns of a sent alert before its fallback goes out.
 */
export const REPORT_RETRY_DELAYS_MS = [1_000, 4_000, 15_000, 40_000, 60_000, 90_000];

/** API answers a retry cannot change. An auth refusal can pass with a deploy, so it is retried. */
const REFUSALS = new Set([400, 404, 409, 410, 422]);

export function isRefusal(error: unknown): boolean {
  const status = typeof error === "object" && error !== null && "status" in error ? error.status : undefined;
  return typeof status === "number" && REFUSALS.has(status);
}

/** Records an alert's outcome, tried again after an error that can pass. Rejects with the last error. */
export async function reportOutcome(report: () => Promise<void>): Promise<void> {
  for (const delay of REPORT_RETRY_DELAYS_MS) {
    try {
      return await report();
    } catch (error) {
      if (isRefusal(error)) throw error;
    }
    await new Promise((resolve) => setTimeout(resolve, delay));
  }
  await report();
}
