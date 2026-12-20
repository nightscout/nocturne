import { remoteErrorMessage } from "#lib/api/remote-error.js";

/** What a chart shows in place of its data when the read failed, whatever the status was. */
export function chartReadFailed(): string {
  return "The chart data could not be loaded.";
}

/** {@link chartReadFailed}, or the reason the API gave for a refusal the viewer can act on. */
export function chartReadError(err: unknown): string {
  return remoteErrorMessage(err, chartReadFailed());
}
