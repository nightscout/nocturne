/** The element id of the "Fill in missing history" card, which a link to it names. */
export const REPULL_HISTORY_ID = "fill-in-missing-history";

/**
 * Whether a reader with these permissions gets the card. The endpoint behind it is [RequireAdmin].
 * Gating on the same permissions keeps an ordinary member from being offered a button that can only
 * 403.
 */
export const canRepullHistory = (permissions: readonly string[]): boolean =>
  permissions.includes("*") || permissions.includes("admin");
