import type { SharedGuideId } from "./guide-ids.js";
import type { InstallGuide } from "./guide.svelte.js";

/**
 * What a section is for: to get a domain name and know what is necessary, to install Nocturne, or
 * to open the new site. The setup guide has a step for each, and says the last one itself.
 */
export type InstallPart = "domain" | "server" | "site";

export interface InstallSection {
  /** Its heading, and its component in the `bodies.ts` of the guide. */
  readonly id: string;
  readonly title: string;
  readonly part: InstallPart;
  /** The number in the heading. Missing for a section before the first step. */
  readonly step?: number;
  /** The value reported to analytics, where the heading has one. */
  readonly installStep?: string;
  /** The page has no such section. */
  readonly onlyInSetupGuide?: true;
}

type Reader = Pick<InstallGuide, "host" | "duckDns" | "inSetupGuide">;
const UNKNOWN: Reader = { host: null, duckDns: false, inSetupGuide: false };

const needs = (title = "Before you start"): InstallSection => ({
  id: "before-you-start",
  title,
  part: "domain",
});

/**
 * A person with a domain of another provider does not need it. In the setup guide it stays, because
 * the field for the domain is above it, and a part of a DuckDNS name is a valid domain too.
 */
function duckDns({ host, duckDns: chosen, inSetupGuide }: Reader, only?: true): InstallSection[] {
  if (host && !chosen && !inSetupGuide) return [];
  const title = only
    ? "A free domain from DuckDNS"
    : chosen
      ? "Your DuckDNS token"
      : "No domain yet? Get one from DuckDNS";
  return [{ id: "duckdns", title, part: "domain", ...(only && { onlyInSetupGuide: only }) }];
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
          part: "domain",
          installStep: "1",
        },
        { id: "step-2", step: 2, title: "Run the installer", part: "server", installStep: "2" },
        { id: "step-3", step: 3, title: "Create your first site", part: "site", installStep: "3" },
      ];
    case "oracle-cloud":
      return [
        needs("What you need"),
        ...duckDns(reader),
        { id: "keep-free", title: "Before you start: keeping it free", part: "server" },
        { id: "step-1", step: 1, title: "Open Cloud Shell", part: "server", installStep: "1" },
        { id: "step-2", step: 2, title: "Run the installer", part: "server", installStep: "2" },
        { id: "step-3", step: 3, title: "Add the DNS records", part: "server", installStep: "3" },
        { id: "step-4", step: 4, title: "Create your first site", part: "site", installStep: "4" },
      ];
    case "proxmox":
      return [
        needs(),
        ...duckDns(reader, true),
        {
          id: "step-1-run-the-installer",
          step: 1,
          title: "Run the installer",
          part: "server",
          installStep: "1",
        },
        {
          id: "step-2-connect-nocturne-to-the-internet",
          step: 2,
          title: "Connect Nocturne to the internet",
          part: "server",
          installStep: "2",
        },
        {
          id: "step-3-create-your-first-site",
          step: 3,
          title: "Create your first site",
          part: "site",
          installStep: "3",
        },
      ];
    case "portainer":
      return [
        needs(),
        ...duckDns(reader, true),
        { id: "keys", step: 1, title: "Make your keys and passwords", part: "server" },
        { id: "deploy", step: 2, title: "Deploy in Portainer", part: "server" },
        { id: "verify", step: 3, title: "Open your site", part: "site", installStep: "verify" },
      ];
    case "home-assistant":
      return [
        needs(),
        ...duckDns(reader, true),
        {
          id: "step-1-add-the-repository",
          step: 1,
          title: "Add the repository",
          part: "server",
          installStep: "1",
        },
        {
          id: "step-2-set-the-options",
          step: 2,
          title: "Set the options",
          part: "server",
          installStep: "2",
        },
        {
          id: "step-3-start-the-app",
          step: 3,
          title: "Start the app",
          part: "server",
          installStep: "3",
        },
        {
          id: "step-4-create-your-first-site",
          step: 4,
          title: "Create your first site",
          part: "site",
          installStep: "4",
        },
      ];
  }
}

export function sectionHeading({ step, title }: InstallSection): string {
  return step ? `Step ${step}: ${title}` : title;
}

/** Where to read one part on the page of the guide, and the heading to stop before. */
export function readingRange(id: SharedGuideId, part: "domain" | "server") {
  const sections = installSections(id).filter((section) => !section.onlyInSetupGuide);
  const from = sections.findIndex((section) => section.part === part);
  const until = sections.find((section, index) => index > from && section.part !== part)!;
  return {
    // @wc-ignore
    href: `/docs/installation/${id}${from > 0 ? `#${sections[from].id}` : ""}` as const,
    from: sectionHeading(sections[from]),
    until: sectionHeading(until),
  };
}

/** The numbered steps, for the bar of the page. */
export const guideSteps = (id: SharedGuideId) => installSections(id).filter(({ step }) => step);
