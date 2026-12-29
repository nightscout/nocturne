import type { Component } from "svelte";
import type { SharedGuideId } from "../install/guide-ids.js";
import { InstallGuide } from "../install/guide.svelte.js";

interface InstallParts {
  readonly bodies: Readonly<Record<string, Component>>;
  /** For a guide that makes the keys file. */
  readonly envTemplate?: string;
}

/** The sections of one guide. The setup guide loads only those of the person's own server. */
export const INSTALL_PARTS: Readonly<Record<SharedGuideId, () => Promise<InstallParts>>> = {
  "install-script": () => import("../install/install-script/bodies.js"),
  "oracle-cloud": () => import("../install/oracle-cloud/bodies.js"),
  proxmox: () => import("../install/proxmox/bodies.js"),
  portainer: () => import("../install/portainer/bodies.js"),
  "home-assistant": () => import("../install/home-assistant/bodies.js"),
};

/** Kept until the page closes, so that a screen that opens again has the same keys. */
const installations = new Map<SharedGuideId, InstallGuide>();

export function installationOf(id: SharedGuideId, envTemplate?: string): InstallGuide {
  let installation = installations.get(id);
  if (!installation) {
    installation = new InstallGuide({ id, envTemplate, inSetupGuide: true });
    installations.set(id, installation);
  }
  return installation;
}

export function forgetInstallations(): void {
  installations.clear();
}
