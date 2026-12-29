import Server from "@lucide/svelte/icons/server";
import type { Component } from "svelte";
import type { InstallPlaceId } from "./guide-ids.js";

export interface InstallPlace {
  readonly id: InstallPlaceId;
  readonly title: string;
  readonly description?: string;
  /** Other words a person can search for. */
  readonly search?: string;
  /** The name of a logo, for `resolveLogoSrc` of the app. */
  readonly logo?: string;
  readonly icon?: Component;
}

/** The answers to where Nocturne will run, for the installation page and the setup guide. */
export function installPlaces(): InstallPlace[] {
  return [
    {
      id: "linux",
      title: "A Linux server",
      description: "A VPS, a home server or a Raspberry Pi",
      icon: Server,
      search: "ubuntu debian",
    },
    {
      id: "oracle-cloud",
      title: "No server yet",
      description: "Make a free one at Oracle Cloud.",
      logo: "oracle",
    },
    { id: "proxmox", title: "Proxmox VE", logo: "proxmox" },
    { id: "portainer", title: "Portainer", logo: "portainer.jpg", search: "docker" },
    { id: "home-assistant", title: "Home Assistant", logo: "home-assistant" },
  ];
}
