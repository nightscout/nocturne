/** Read of the tenant's UI settings blob. Sections save through generated commands. */
import { getRequestEvent, query } from "$app/server";
import { error } from "@sveltejs/kit";
import { errorStatus } from "#lib/forms/submit-error.js";
import { settingsLoadFailed } from "./ui-settings-messages.svelte";

export const getUiSettings = query(async () => {
  const { locals } = getRequestEvent();

  try {
    return await locals.apiClient.uiSettings.getUISettings();
  } catch (err) {
    if (errorStatus(err) === 401) locals.answerUnauthorizedQuery();

    console.error("Error loading UI settings:", err);
    throw error(500, settingsLoadFailed());
  }
});
