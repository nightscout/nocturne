/** Remote functions for manual compatibility testing */
import { getRequestEvent, query } from "$app/server";
import { error } from "@sveltejs/kit";
import { ManualTestRequestSchema } from "@nocturne/api-client/schemas";
import { errorStatus } from "#lib/forms/submit-error.js";
import { comparisonNotRun } from "#lib/api/remote-messages.svelte.js";

/** Run a manual compatibility test between Nightscout and Nocturne */
export const runCompatibilityTest = query(ManualTestRequestSchema, async (request) => {
  const { locals } = getRequestEvent();
  const { apiClient } = locals;
  try {
    // Call the test endpoint via the API client
    const result = await apiClient.compatibility.testApiComparison(request);
    return result;
  } catch (err) {
    console.error("Error running compatibility test:", err);
    if (errorStatus(err)) {
      throw err;
    }
    throw error(500, comparisonNotRun());
  }
});
