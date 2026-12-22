import type { ProfileInUse } from "#lib/api/index.js";
import { getActivationStatus } from "#lib/api/generated/profileActivations.generated.remote.js";
import { satisfiesScope } from "#lib/authorization/scopes.js";
import { getDataSourceDisplayName } from "./data-source-display.svelte.js";
import {
  isProfileSetting,
  type MissingTherapySettingValue,
  type ProfileManager,
} from "./missing-therapy-setting.svelte.js";

/** The name of the app or service a therapy profile comes from, or null when it does not say. */
export function profileSourceName(
  profile: Pick<ProfileInUse, "dataSource" | "enteredBy"> | null | undefined
): string | null {
  return getDataSourceDisplayName(profile?.dataSource) ?? profile?.enteredBy ?? null;
}

/**
 * The app that manages the profile in use, null when a person sets that profile here, and undefined
 * while that is not known: no answer yet, a failed read, or a server that does not name the
 * profile. Asks only when one of the missing `settings` is held by the profile and the reader can
 * read it, so a site with nothing missing sends no request. Read it in a `$derived`.
 */
export function activeProfileManager(
  settings: readonly MissingTherapySettingValue[],
  granted: readonly string[] | undefined
): ProfileManager | null | undefined {
  if (!settings.some(isProfileSetting) || !satisfiesScope(granted ?? [], "therapy.read")) {
    return undefined;
  }

  const profile = getActivationStatus(undefined).current?.profileInUse;
  if (!profile) return undefined;
  if (!profile.isExternallyManaged) return null;
  return { app: profileSourceName(profile), profileName: profile.name ?? null };
}
