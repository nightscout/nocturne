import Server from "@lucide/svelte/icons/server";
import type { Component } from "svelte";
import type { InstallPlaceId } from "./guide-ids.js";

export interface InstallPlace {
  readonly id: InstallPlaceId;
  readonly title: string;
  readonly description?: string;
  /**
   * The cost, the time, what can delay it, and the work after it, as the installation guides and
   * the compose files say it.
   */
  readonly facts: readonly string[];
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
      facts: [
        "Cost: a rented server has a monthly price, and your own server has none.",
        "Time: the speed of your internet connection decides how long the installation takes. The steps before it take longer.",
        "Delay: the installer waits for your domain for up to 10 minutes.",
        "Later: Nocturne updates itself. The backups and the rest of the server are your job.",
      ],
      icon: Server,
      search: "ubuntu debian",
    },
    {
      id: "oracle-cloud",
      title: "No server yet",
      description: "Make a free one at Oracle Cloud.",
      facts: [
        "Cost: free, but Oracle verifies a payment card.",
        "Time: the speed of the downloads decides how long the installation takes. The steps before it take longer.",
        "Delay: Oracle can have no free server that day. The installer then tries for 30 minutes.",
        "Later: Nocturne updates itself. The backups and the rest of the server are your job.",
      ],
      logo: "oracle",
    },
    {
      id: "proxmox",
      title: "Proxmox VE",
      facts: [
        "Cost: none on a server that you have.",
        "Time: the installer needs 5 to 15 minutes, and more while it waits for the ports. The steps before it take longer.",
        "Delay: you open ports on your router before it can finish.",
        "Later: Nocturne updates itself. The backups and the rest of the server are your job.",
      ],
      logo: "proxmox",
    },
    {
      id: "portainer",
      title: "Portainer",
      facts: [
        "Cost: none on a server that you have.",
        "Time: the speed of your internet connection decides how long the installation takes. The steps before it take longer.",
        "Delay: your domain must point to the server first.",
        "Later: Nocturne updates itself. The backups and the rest of the server are your job.",
      ],
      logo: "portainer.jpg",
      search: "docker",
    },
    {
      id: "home-assistant",
      title: "Home Assistant",
      facts: [
        "Cost: none on the Home Assistant that you have.",
        "Time: the first start needs a few minutes. The steps before it take longer.",
        "Delay: you open ports on your router first.",
        "Later: you install each update in Home Assistant. Its backups include Nocturne.",
      ],
      logo: "home-assistant",
    },
  ];
}
