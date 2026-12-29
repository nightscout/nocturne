/** The installation guides whose sections are also screens of the setup guide. */
export const SHARED_GUIDE_IDS = [
  "install-script",
  "oracle-cloud",
  "proxmox",
  "portainer",
  "home-assistant",
] as const;
export type SharedGuideId = (typeof SHARED_GUIDE_IDS)[number];

/** Where Nocturne can run, and the guide to use there. */
const PLACE_GUIDES = {
  linux: "install-script",
  "oracle-cloud": "oracle-cloud",
  proxmox: "proxmox",
  portainer: "portainer",
  "home-assistant": "home-assistant",
} as const satisfies Record<string, SharedGuideId>;
export type InstallPlaceId = keyof typeof PLACE_GUIDES;

export const INSTALL_PLACE_IDS = [
  "linux",
  "oracle-cloud",
  "proxmox",
  "portainer",
  "home-assistant",
] as const satisfies readonly InstallPlaceId[];

/** Without an answer, a server is one with Linux. */
export const suggestedGuide = (place: InstallPlaceId = "linux"): SharedGuideId =>
  PLACE_GUIDES[place];
