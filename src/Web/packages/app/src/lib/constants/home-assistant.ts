/**
 * The Nocturne integration for Home Assistant. The setup guide of the docs and the page of the
 * connector read this. A test compares the skill for agents with it, which cannot import it. Nobody
 * confirmed the Marketplace with this repository yet, and each of the three places says so.
 */
// @wc-ignore
export const HOME_ASSISTANT = {
  repository: "https://github.com/ryceg/nocturne-homeassistant",
  /** The first version with the Marketplace, on which HACS cannot be installed. */
  marketplaceFrom: "2026.11",
  /** The last version that uses HACS. */
  hacsUntil: "2026.10",
} as const;
