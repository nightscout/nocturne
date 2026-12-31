import { TherapySource, type TherapySettings } from "#lib/api/index.js";
import { getActivationStatus } from "#lib/api/generated/profileActivations.generated.remote.js";
import { held } from "#lib/api/held-query.svelte.js";
import { satisfiesScope } from "#lib/authorization/scopes.js";
import { getDataSourceDisplayName } from "./data-source-display.svelte.js";
import {
  isProfileSetting,
  type EnteredHere,
  type MissingTherapySettingValue,
  type ProfileManager,
} from "./missing-therapy-setting.svelte.js";

/** The name of the app or service a therapy profile comes from, or null when it does not say. */
export function profileSourceName(
  profile: Pick<TherapySettings, "dataSource" | "enteredBy"> | null | undefined
): string | null {
  return getDataSourceDisplayName(profile?.dataSource) ?? profile?.enteredBy ?? null;
}

/**
 * Who manages the profile in use: the app that sent it, "nobody" when no profile is stored, null
 * when a person entered it here, and undefined while that is not known: no answer yet, a failed
 * read, or a server that does not say where the profile comes from. Asks only when one of the
 * missing `settings` is held by the profile and the reader can read it, so a site with nothing
 * missing sends no request. Read it in a `$derived`.
 */
export function activeProfileManager(
  settings: readonly MissingTherapySettingValue[],
  granted: readonly string[] | undefined
): ProfileManager | EnteredHere | "nobody" | undefined {
  if (!settings.some(isProfileSetting) || !satisfiesScope(granted ?? [], "therapy.read")) {
    return undefined;
  }

  const profile = held(getActivationStatus(undefined)).current?.profileInUse;
  switch (profile?.source) {
    case undefined:
      return undefined;
    case TherapySource.Entered:
      return { enteredHere: true, profileName: profile?.name ?? null };
    case TherapySource.None:
      return "nobody";
    default:
      return {
        app: profile?.sourceName ?? null,
        imported: profile?.source === TherapySource.Imported,
        profileName: profile?.name ?? null,
      };
  }
}
