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

interface Installation {
  readonly guide: InstallGuide;
  readonly stop: () => void;
}

/** Kept until the page closes, so that a screen that opens again has the same keys. */
let installations: Partial<Record<SharedGuideId, Installation>> = {};

function begin(id: SharedGuideId, envTemplate?: string): Installation {
  let guide!: InstallGuide;
  // Without a root of its own, the first screen owns the guide, and its keys file stops to follow
  // the domain when that screen closes.
  const stop = $effect.root(() => {
    guide = new InstallGuide({ id, envTemplate, inSetupGuide: true });
  });
  return { guide, stop };
}

export function installationOf(id: SharedGuideId, envTemplate?: string): InstallGuide {
  return (installations[id] ??= begin(id, envTemplate)).guide;
}

export function forgetInstallations(): void {
  for (const { stop } of Object.values(installations)) stop();
  installations = {};
}
