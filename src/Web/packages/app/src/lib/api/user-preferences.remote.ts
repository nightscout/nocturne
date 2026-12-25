/** Remote functions for user preferences management */
import { getRequestEvent, command } from "$app/server";
import { z } from "zod";
import { UserDisplayPreferencesSchema } from "@nocturne/api-client/schemas";
import { updatePreferences } from "#lib/api/generated/userPreferences.generated.remote.js";

const updateLanguageSchema = z.object({
  preferredLanguage: z.string(),
});

/**
 * Update the current user's language preference
 *
 * @param preferredLanguage The language code to set (e.g., "en", "fr")
 */
export const updateLanguagePreference = command(
  updateLanguageSchema,
  async ({ preferredLanguage }) => {
    const { locals } = getRequestEvent();

    if (!locals.isAuthenticated || !locals.user) return null;

    try {
      return await updatePreferences({ preferredLanguage });
    } catch (err) {
      console.error("Error updating language preference:", err);
      // A failed save must not break the UI.
      return null;
    }
  }
);

/**
 * Update the current user's display preferences (units, time format, theme, chart style, widgets).
 * Merged server-side over the stored blob, so a partial payload is fine.
 */
export const updateDisplayPreferences = command(
  UserDisplayPreferencesSchema,
  async (preferences) => {
    const { locals } = getRequestEvent();

    // Guests keep client-only preferences.
    if (!locals.isAuthenticated || !locals.user) return null;

    try {
      return await updatePreferences({ preferences });
    } catch (err) {
      console.error("Error updating display preferences:", err);
      // A failed save must not break the UI.
      return null;
    }
  }
);
