import type { ArtworkId, PaletteId } from "water-ui";

export interface DocsHero {
  artwork: ArtworkId;
  palette: PaletteId;
}

/**
 * The hero painting for each docs page, keyed by the slug under `/docs`. The docs layout places it;
 * a page does not render its own.
 */
export const DOCS_HERO: Record<string, DocsHero> = {
  // Landing and installation
  "": { artwork: "paint-palette", palette: "dusk" },
  "getting-started": { artwork: "sunrise", palette: "ember" },
  "managed-service": { artwork: "apartment", palette: "dusk" },
  installation: { artwork: "world-globe", palette: "water" },
  "installation/install-script": { artwork: "spanner", palette: "water" },
  "installation/docker-compose": { artwork: "overlapping-shapes", palette: "dusk" },
  "installation/podman": { artwork: "overlapping-shapes", palette: "moonlight" },
  "installation/portainer": { artwork: "suitcase", palette: "dusk" },
  "installation/oracle-cloud": { artwork: "chat-bubble", palette: "water" },
  "installation/proxmox": { artwork: "overlapping-shapes", palette: "slate" },
  "installation/home-assistant": { artwork: "apartment", palette: "moss" },
  "installation/kubernetes": { artwork: "world-globe", palette: "slate" },
  "installation/byo-postgres": { artwork: "key", palette: "ember" },
  "installation/reverse-proxy": { artwork: "shield", palette: "water" },
  "installation/lost-env-file": { artwork: "key", palette: "moonlight" },
  "installation/move-server": { artwork: "suitcase", palette: "water" },

  // Authentication
  authentication: { artwork: "people-group", palette: "dusk" },
  "authentication/passkeys": { artwork: "crescent-moon", palette: "moonlight" },
  "authentication/google": { artwork: "magnifying-glass", palette: "water" },
  "authentication/github": { artwork: "github-mark", palette: "slate" },
  "authentication/apple": { artwork: "shield", palette: "slate" },
  "authentication/oidc": { artwork: "plug", palette: "slate" },
  "authentication/request-membership": { artwork: "exclamation-mark", palette: "ember" },

  // Sharing and privacy
  sharing: { artwork: "heart", palette: "ember" },
  "sharing/public-link": { artwork: "moonlit-shoreline", palette: "moonlight" },
  "sharing/members": { artwork: "footprints", palette: "moss" },
  "sharing/guest-links": { artwork: "stopwatch", palette: "slate" },
  "sharing/clock": { artwork: "clock", palette: "slate" },

  // Food and carbs
  food: { artwork: "apple", palette: "moss" },
  "food/carbs": { artwork: "pizza-slice", palette: "ember" },
  "food/meals": { artwork: "calendar", palette: "moonlight" },
  "food/catalog": { artwork: "report-pages", palette: "slate" },
  "food/deduplication": { artwork: "confirmation-mark", palette: "moss" },

  // Bots
  bots: { artwork: "chat-bubble", palette: "water" },
  "bots/discord": { artwork: "people-group", palette: "dusk" },
  "bots/telegram": { artwork: "phone", palette: "slate" },
  "bots/slack": { artwork: "linked-rings", palette: "dusk" },
  "bots/whatsapp": { artwork: "chat-bubble", palette: "water" },

  // Devices, data and operations
  "connecting-apps": { artwork: "connected-shores", palette: "water" },
  "connecting-apps/device-flow": { artwork: "blood-drop", palette: "ember" },
  "connecting-apps/aid-app-keys": { artwork: "key", palette: "dusk" },
  "connecting-apps/n8n": { artwork: "plug", palette: "moss" },
  "connecting-apps/alexa": { artwork: "chat-bubble", palette: "moonlight" },
  "alerts/email": { artwork: "alarm-bell", palette: "moonlight" },
  configuration: { artwork: "spanner", palette: "slate" },
  observability: { artwork: "distant-mountains", palette: "slate" },
  "usage-report": { artwork: "shield", palette: "slate" },
  "page-counts": { artwork: "shield", palette: "slate" },
  sdks: { artwork: "magnifying-glass", palette: "water" },
  "ai-skills": { artwork: "linked-rings", palette: "moonlight" },
  "windows-widget": { artwork: "phone", palette: "slate" },
  "windows-widget-privacy": { artwork: "shield", palette: "water" },
  "browser-extension": { artwork: "alarm-bell", palette: "dusk" },
  "browser-extension-privacy": { artwork: "shield", palette: "water" },
  pebble: { artwork: "clock", palette: "moss" },
  "pebble-privacy": { artwork: "shield", palette: "water" },
  "samsung-tv": { artwork: "moonlit-shoreline", palette: "dusk" },
  "samsung-tv-privacy": { artwork: "shield", palette: "water" },
};
