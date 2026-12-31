/**
 * The scopes a live guest's grant must cover to open each signed-in section, or null where no guest
 * may: the section acts on a person's own account. The page guard (`requireSignedIn`) and the
 * sidebar read this one map.
 */
export const SECTION_ACCESS = {
  community: null,
  bodySites: null,
  notifications: null,
  notes: null,
  oauth: null,
  settings: null,
  guidedSetup: null,
  tools: ["reports.read", "devices.read"],
  trackers: ["alerts.read"],
} as const satisfies Record<string, readonly string[] | null>;
