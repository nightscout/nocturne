import Server from "@lucide/svelte/icons/server";
import type { Component } from "svelte";
import type { InstallPlaceId } from "./guide-ids.js";

export interface InstallPlace {
  readonly id: InstallPlaceId;
  readonly title: string;
  readonly description?: string;
  /** The cost, the time and what can delay it, as the installation guides say it. */
  readonly facts: string;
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
      facts:
        "Cost: a rented server has a monthly price, and your own server has none. Time: the first start needs a few minutes for the downloads. Delay: the installer waits for your domain for up to 10 minutes.",
      icon: Server,
      search: "ubuntu debian",
    },
    {
      id: "oracle-cloud",
      title: "No server yet",
      description: "Make a free one at Oracle Cloud.",
      facts:
        "Cost: free, but Oracle verifies a payment card. Time: the new server starts first, and then it needs a few minutes for the downloads. Delay: Oracle can have no free server that day. The installer then tries for 30 minutes.",
      logo: "oracle",
    },
    {
      id: "proxmox",
      title: "Proxmox VE",
      facts:
        "Cost: none on a server that you have. Time: the installer needs 5 to 15 minutes. Delay: you open ports on your router before it can finish.",
      logo: "proxmox",
    },
    {
      id: "portainer",
      title: "Portainer",
      facts:
        "Cost: none on a server that you have. Time: the first start needs a few minutes for the downloads. Delay: your domain must point to the server first.",
      logo: "portainer.jpg",
      search: "docker",
    },
    {
      id: "home-assistant",
      title: "Home Assistant",
      facts:
        "Cost: none on the Home Assistant that you have. Time: the first start needs a few minutes. Delay: you open ports on your router first.",
      logo: "home-assistant",
    },
  ];
}
