/**
 * The Nocturne integration for Home Assistant, and the names that a person sees on the way to it.
 * The setup guide of the docs and the page of the connector read this. A test compares the skill
 * for agents with it, which cannot import it.
 */
// @wc-ignore
export const HOME_ASSISTANT = {
  repository: "https://github.com/ryceg/nocturne-homeassistant",
  /** The first version with the Marketplace, on which HACS cannot be installed. */
  marketplaceFrom: "2026.11",
  /** The last version that uses HACS. */
  hacsUntil: "2026.10",
  /** Nocturne is not in the list of the Marketplace, so a person adds it from its address. */
  marketplace: { add: "Add from link", field: "GitHub link", install: "Install" },
  hacs: { add: "Custom repositories" },
} as const;
