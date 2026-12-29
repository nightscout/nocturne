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

export const placeOf = (guide: SharedGuideId): InstallPlaceId | undefined =>
  INSTALL_PLACE_IDS.find((place) => PLACE_GUIDES[place] === guide);

/** Without an answer, there is probably no server, so the guide is the one that makes it. */
export const suggestedGuide = (place: InstallPlaceId = "oracle-cloud"): SharedGuideId =>
  PLACE_GUIDES[place];

/** The steps of the setup guide for an own server. `install-server` ends each installation. */
export type InstallStepKind =
  | "get-domain"
  | "check-server"
  | "create-oracle-account"
  | "keep-free"
  | "point-domain"
  | "connect-to-server"
  | "open-cloud-shell"
  | "make-keys"
  | "add-template"
  | "add-repository"
  | "set-options"
  | "open-ports"
  | "run-installer"
  | "install-server";

export interface InstallStep {
  readonly kind: InstallStepKind;
  /** The section of the guide that has the text of the step. */
  readonly section: string;
}

/**
 * The steps of one installation, in their order. A person with a domain that is not from DuckDNS
 * makes its records.
 */
export function installSteps(guide: SharedGuideId, ownDomain = false): readonly InstallStep[] {
  const domain: InstallStep = { kind: "get-domain", section: "duckdns" };
  const check: InstallStep = { kind: "check-server", section: "before-you-start" };
  switch (guide) {
    case "install-script":
      return [
        domain,
        check,
        ...(ownDomain ? [{ kind: "point-domain", section: "step-1" } as const] : []),
        { kind: "connect-to-server", section: "connect" },
        { kind: "install-server", section: "step-2" },
      ];
    case "oracle-cloud":
      return [
        domain,
        { kind: "create-oracle-account", section: "account" },
        { kind: "keep-free", section: "keep-free" },
        { kind: "open-cloud-shell", section: "step-1" },
        // The installer prints the address for the records, and waits for them.
        ...(ownDomain
          ? ([
              { kind: "run-installer", section: "step-2" },
              { kind: "install-server", section: "step-3" },
            ] as const)
          : [{ kind: "install-server", section: "step-2" } as const]),
      ];
    case "proxmox":
      return [
        domain,
        check,
        { kind: "run-installer", section: "step-1-run-the-installer" },
        // The installer shows the address of the container, and then waits for the ports.
        { kind: "open-ports", section: "ports" },
        { kind: "install-server", section: "run-again" },
      ];
    case "portainer":
      return [
        domain,
        check,
        { kind: "make-keys", section: "keys" },
        { kind: "add-template", section: "template-url" },
        { kind: "install-server", section: "form" },
      ];
    case "home-assistant":
      return [
        domain,
        check,
        { kind: "add-repository", section: "step-1-add-the-repository" },
        { kind: "set-options", section: "step-2-set-the-options" },
        { kind: "open-ports", section: "ports" },
        { kind: "install-server", section: "step-3-start-the-app" },
      ];
  }
}

const STEP_KINDS: readonly string[] = SHARED_GUIDE_IDS.flatMap((guide) =>
  installSteps(guide, true).map(({ kind }) => kind)
);
export const isInstallStep = (kind: string): kind is InstallStepKind => STEP_KINDS.includes(kind);
