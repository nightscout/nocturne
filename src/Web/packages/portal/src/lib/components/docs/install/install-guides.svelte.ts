import type { SharedGuideId } from "./guide-ids.js";
import type { InstallGuide } from "./guide.svelte.js";

export interface InstallSection {
  /** Its heading, and its component in the `bodies.ts` of the guide. */
  readonly id: string;
  readonly title: string;
  /** The number in the heading. Missing for a section before the first step. */
  readonly step?: number;
  /** The value reported to analytics, where the heading has one. */
  readonly installStep?: string;
}

type Reader = Pick<InstallGuide, "host" | "duckDns">;
const UNKNOWN: Reader = { host: null, duckDns: false };

const needs = (title = "Before you start"): InstallSection => ({ id: "before-you-start", title });

/** For a page that has this help. A person with a domain of another provider does not need it. */
function duckDns({ host, duckDns: chosen }: Reader): InstallSection[] {
  if (host && !chosen) return [];
  return [
    {
      id: "duckdns",
      title: chosen ? "Your DuckDNS token" : "No domain yet? Get one from DuckDNS",
    },
  ];
}

/** The sections of a guide that it shares with the setup guide, in their order. */
export function installSections(id: SharedGuideId, reader: Reader = UNKNOWN): InstallSection[] {
  switch (id) {
    case "install-script":
      return [
        needs(),
        ...duckDns(reader),
        {
          id: "step-1",
          step: 1,
          title: "Point your domain at the server",
          installStep: "1",
        },
        { id: "step-2", step: 2, title: "Run the installer", installStep: "2" },
        { id: "step-3", step: 3, title: "Create your first site", installStep: "3" },
      ];
    case "oracle-cloud":
      return [
        needs("What you need"),
        ...duckDns(reader),
        { id: "keep-free", title: "Before you start: keeping it free" },
        { id: "step-1", step: 1, title: "Open Cloud Shell", installStep: "1" },
        { id: "step-2", step: 2, title: "Run the installer", installStep: "2" },
        { id: "step-3", step: 3, title: "Add the DNS records", installStep: "3" },
        { id: "step-4", step: 4, title: "Create your first site", installStep: "4" },
      ];
    case "proxmox":
      return [
        needs(),
        {
          id: "step-1-run-the-installer",
          step: 1,
          title: "Run the installer",
          installStep: "1",
        },
        {
          id: "step-2-connect-nocturne-to-the-internet",
          step: 2,
          title: "Connect Nocturne to the internet",
          installStep: "2",
        },
        {
          id: "step-3-create-your-first-site",
          step: 3,
          title: "Create your first site",
          installStep: "3",
        },
      ];
    case "portainer":
      return [
        needs(),
        { id: "keys", step: 1, title: "Make your keys and passwords" },
        { id: "deploy", step: 2, title: "Deploy in Portainer" },
        { id: "verify", step: 3, title: "Open your site", installStep: "verify" },
      ];
    case "home-assistant":
      return [
        needs(),
        {
          id: "step-1-add-the-repository",
          step: 1,
          title: "Add the repository",
          installStep: "1",
        },
        {
          id: "step-2-set-the-options",
          step: 2,
          title: "Set the options",
          installStep: "2",
        },
        {
          id: "step-3-start-the-app",
          step: 3,
          title: "Start the app",
          installStep: "3",
        },
        {
          id: "step-4-create-your-first-site",
          step: 4,
          title: "Create your first site",
          installStep: "4",
        },
      ];
  }
}

export function sectionHeading({ step, title }: InstallSection): string {
  return step ? `Step ${step}: ${title}` : title;
}

/** The numbered steps, for the bar of the page. */
export const guideSteps = (id: SharedGuideId) => installSections(id).filter(({ step }) => step);
