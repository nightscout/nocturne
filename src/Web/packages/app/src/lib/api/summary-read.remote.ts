import { command, getRequestEvent } from "$app/server";
import { error } from "@sveltejs/kit";
import { errorStatus } from "#lib/forms/submit-error.js";

/**
 * The answer of `getSummary()` for this call alone. A command although it changes nothing: a query
 * does not say which of its open requests an answer is for, so its answer cannot be dated.
 */
export const readSummary = command(async () => {
  const { locals } = getRequestEvent();
  try {
    return await locals.apiClient.summary.getSummary();
  } catch (err) {
    const status = errorStatus(err);
    if (status === 401) locals.answerUnauthorizedCommand();
    if (status !== undefined && status >= 400 && status < 500) error(status, "Request rejected");
    console.error("Error reading the summary:", err);
    error(500, "Failed to read the summary");
  }
});
