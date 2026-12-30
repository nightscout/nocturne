import type { InstallStepKind, SharedGuideId } from "../install/guide-ids.js";
import { readingRange } from "../install/install-guides.svelte.js";
import type { PlanStep } from "./plan.js";
import type { Fix, StepAction, StepText } from "./types.js";

type Words = Omit<StepText, "install" | "action">;

/** The way out, on the steps where people give up. */
const PROVIDER = (): Fix => ({
  problem: "I do not want to do this myself",
  fix: "A provider can run Nocturne for you. Change your answer in My plan.",
});
const DNS = (): Fix => ({
  problem: "The installer says “Waiting for DNS” or “Installed, not answering yet”",
  fix: "The server continues alone, and starts Nocturne when the domain points to it. Make sure that the domain has the address of the server, and that ports 80 and 443 are open. Then wait some minutes, or run the same command again to see “Done”.",
});
const RUN_AGAIN = (): Fix => ({
  problem: "The installer stops with an error",
  fix: "Run the same command again. It continues, and it does not change keys that exist.",
});
const TOKEN = (): Fix => ({
  problem: "DuckDNS does not accept the token",
  fix: "Copy the token again from the top of the page at duckdns.org. Make sure that your domain is in the list there. Then paste the token again.",
});
const CLAIM = () =>
  "When it works, open your new site immediately. The first person who opens it can create the owner account.";
const SAVE_KEY = () => "At the end, it shows the instance key. Save it in a password manager.";

function domainWords(guide: SharedGuideId): Words {
  const words = {
    title: "Get a domain name",
    body: [
      "Your site needs a name on the internet. A free name from DuckDNS is sufficient. If you own a domain, use that.",
    ],
    device: "here",
    fixes: [
      TOKEN(),
      {
        problem: "I do not want to use a domain and a server",
        fix: "A provider can run Nocturne for you. Change your answer in My plan.",
      },
    ],
  } as const;
  return guide === "portainer"
    ? {
        ...words,
        fixes: words.fixes.slice(1),
        sees: "Your own domain name. A DuckDNS name also has the address of your server.",
      }
    : {
        ...words,
        body: [
          ...words.body,
          ...(guide === "home-assistant"
            ? [
                "First, make sure that you have Home Assistant OS or Home Assistant Supervised. Home Assistant Container and Home Assistant Core cannot install apps, so this way does not work there.",
              ]
            : []),
        ],
        sees: "Your own domain name. With DuckDNS, you also have the token.",
      };
}

function checkWords(guide: SharedGuideId): Words {
  const ports: Fix = {
    problem: "I do not know how to open the ports",
    fix: "At home, this is a setting of your router with the name port forwarding. For a rented server, look for the firewall on the page of the server provider.",
  };
  switch (guide) {
    case "proxmox":
      return {
        title: "Check your Proxmox server",
        body: ["Make sure that your server has all of this before you start."],
        device: "computer",
        sees: "The web page of Proxmox, with a version and sufficient memory and space for Nocturne.",
        fixes: [ports, PROVIDER()],
      };
    case "portainer":
      return {
        title: "Check your Portainer server",
        body: ["Make sure that your server has all of this before you start."],
        device: "computer",
        sees: "The web page of Portainer. Your domain points to the server, and the two ports are open.",
        fixes: [ports, PROVIDER()],
      };
    case "home-assistant":
      return {
        title: "Check your Home Assistant",
        body: ["Make sure that it can install apps, and that it has sufficient memory."],
        device: "computer",
        sees: "Home Assistant OS or Home Assistant Supervised as the installation type.",
        fixes: [
          {
            problem: "I have Home Assistant Container or Home Assistant Core",
            fix: "These types cannot install apps. Select a different server, or a provider. Change your answer in My plan.",
          },
          PROVIDER(),
        ],
      };
    default:
      return {
        title: "Check your server",
        body: ["Make sure that your server has all of this before you start."],
        device: "here",
        sees: "A Linux server that you can use as root, with the two ports open.",
        fixes: [
          {
            problem: "I do not have a server",
            fix: "You can make a free one at Oracle Cloud, or a provider can run Nocturne for you. Change your answer in My plan.",
          },
          ports,
        ],
      };
  }
}

function lastWords(guide: SharedGuideId, ownDomain: boolean): Words {
  switch (guide) {
    case "install-script":
      return {
        title: "Run the installer",
        body: [SAVE_KEY(), CLAIM()],
        device: "server",
        sees: "The word “Done” from the installer.",
        fixes: [DNS(), TOKEN(), RUN_AGAIN(), PROVIDER()],
      };
    case "oracle-cloud":
      return {
        title: ownDomain ? "Add the DNS records" : "Run the installer",
        body: [
          ...(ownDomain ? ["The installer waits for these records, and then it continues."] : []),
          SAVE_KEY(),
          CLAIM(),
          "On a later day, read “Afterwards” in the installation guide. It says how to keep the key for your server.",
        ],
        device: "computer",
        sees: "The word “Done” from the installer.",
        fixes: [NO_CAPACITY(), ...(ownDomain ? [] : [TOKEN()]), DNS(), RUN_AGAIN(), PROVIDER()],
      };
    case "proxmox":
      return {
        title: "Run the installer again",
        body: [
          "Do this only if the installer did not end with “Done”. The ports are open now, so it can finish.",
          SAVE_KEY(),
          CLAIM(),
        ],
        device: "computer",
        sees: "The word “Done” from the installer.",
        fixes: [DNS(), RUN_AGAIN(), PROVIDER()],
      };
    case "portainer":
      return {
        title: "Fill in the form",
        body: [CLAIM()],
        device: "computer",
        sees: "“Running” at all containers of the nocturne stack in Portainer.",
        fixes: [
          {
            problem: "The page does not show my keys",
            fix: "The page forgets the keys when it loads again. Open the file that you downloaded, and copy the values from it.",
          },
          {
            problem: "A container is not “Running”",
            fix: "Wait some minutes for the downloads. Then select the container, and look at its log for the reason.",
          },
          PROVIDER(),
        ],
      };
    case "home-assistant":
      return {
        title: "Start the app",
        body: [CLAIM()],
        device: "computer",
        sees: "“Nocturne answers on” in the log of the app, with your domain.",
        fixes: [
          {
            problem: "The app stops",
            fix: "The log says which option to change. Change it, select Save, and start the app again.",
          },
          PROVIDER(),
        ],
      };
  }
}

const NO_CAPACITY = (): Fix => ({
  problem: "Oracle has no free server now",
  fix: "The installer tries for 30 minutes. If it stops, run the same command again later. It uses again what it made before.",
});

const WORDS: Readonly<
  Record<InstallStepKind, (guide: SharedGuideId, ownDomain: boolean) => Words>
> = {
  "get-domain": domainWords,
  "check-server": checkWords,
  "create-oracle-account": () => ({
    title: "Create an Oracle Cloud account",
    body: [
      "Oracle verifies you with a payment card.",
      "Select your region with care. You cannot change it later, and the free server can only be there.",
    ],
    device: "computer",
    sees: "The Oracle Cloud console, with your account signed in.",
    fixes: [
      {
        problem: "Oracle does not accept my card or my sign-up",
        fix: "Only Oracle can help with an account. You can also select a different server, or a provider. Change your answer in My plan.",
      },
      PROVIDER(),
    ],
  }),
  "keep-free": () => ({
    title: "Keep the server free and on",
    body: ["Oracle stops a free server that does little work. Select one way to prevent that."],
    device: "computer",
    sees: "Pay As You Go for your account in the Oracle console, or Folding@home selected on this page.",
    fixes: [
      {
        problem: "I do not want Oracle to charge my card",
        fix: "Select Folding@home. The account then stays Always Free, and Oracle cannot charge it.",
      },
      PROVIDER(),
    ],
  }),
  "point-domain": () => ({
    title: "Point your domain at the server",
    body: ["You do this on the page of your domain provider."],
    device: "here",
    sees: "The two records, with the address of your server.",
    fixes: [
      {
        problem: "I do not know the address of the server",
        fix: "Go on without the records. The installer shows them with the correct address, and waits for them.",
      },
    ],
  }),
  "connect-to-server": () => ({
    title: "Connect to your server",
    body: ["The next step needs a line where you can enter commands on the server."],
    device: "computer",
    sees: "A line with the name of the server that ends with $ or #, where you can type.",
    fixes: [
      {
        problem: "I cannot connect",
        fix: "Make sure that the address and the user name are correct, and that the server is on. Some server providers also have a console in the browser, on the page of the server.",
      },
      {
        problem: "The server does not accept the password",
        fix: "Type it again. Nothing shows as you type. Some servers accept only a key: the page of the server provider says how to use it.",
      },
      PROVIDER(),
    ],
  }),
  "open-cloud-shell": () => ({
    title: "Open Cloud Shell",
    body: ["Cloud Shell is a place to enter commands, on the page of Oracle."],
    device: "computer",
    sees: "A line at the bottom of the page, where you can type.",
    fixes: [
      {
        problem: "I do not find the icon",
        fix: "Make the window of the browser wider. The icon is at the top right, with the name “Developer tools”.",
      },
      PROVIDER(),
    ],
  }),
  "make-keys": () => ({
    title: "Save the keys",
    body: [
      "Download the file, save a copy in a safe location, and then select the box below it.",
      "The installation guide makes other keys. Use only the keys of this page.",
    ],
    device: "computer",
    sees: "The file on your computer, and a check mark in the box “I saved a copy of this file”.",
    fixes: [
      {
        problem: "I cannot download the file",
        fix: "Make sure that your domain is in the field of the step “Get a domain name”.",
      },
      {
        problem: "I downloaded a file before",
        fix: "Use that file, and do not mix it with a new one. The page makes new keys each time it loads.",
      },
    ],
  }),
  "add-template": () => ({
    title: "Add the template address",
    body: ["Portainer then knows where to find Nocturne."],
    device: "computer",
    sees: "Nocturne in the list of App Templates.",
    fixes: [
      {
        problem: "Nocturne is not in the list",
        fix: "Make sure that you copied the whole address, and that you selected Save settings. Then load the page again.",
      },
    ],
  }),
  "add-repository": () => ({
    title: "Add Nocturne to Home Assistant",
    body: ["The app store of Home Assistant does not know Nocturne yet."],
    device: "computer",
    sees: "Nocturne as an installed app in Home Assistant.",
    fixes: [
      {
        problem: "Nocturne is not in the app store",
        fix: "Make sure that you copied the whole address, also the part after #. Then load the page again.",
      },
      PROVIDER(),
    ],
  }),
  "set-options": () => ({
    title: "Set the options",
    body: ["The app needs your domain, and a way to serve HTTPS."],
    device: "computer",
    sees: "Your domain in the options of the app, after you select Save.",
    fixes: [
      {
        problem: "I do not find the options",
        fix: "Open the app Nocturne in Home Assistant. The options are on its Configuration tab.",
      },
      PROVIDER(),
    ],
  }),
  "open-ports": (guide, ownDomain) => {
    const target = guide === "proxmox" ? "the container" : "Home Assistant";
    const records = ownDomain ? " Your domain provider shows the two records." : "";
    return {
      title: "Open the ports of your router",
      body: ["Nocturne must be reachable from the internet, so your router sends two ports to it."],
      device: "computer",
      sees: `Ports 80 and 443 in the settings of your router, with the address of ${target}.${records}`,
      fixes: [
        {
          problem: "I do not find this setting",
          fix: "Look for the name port forwarding, or in the manual of the router.",
        },
        {
          problem: "I cannot open the ports of my router",
          fix:
            guide === "proxmox"
              ? "With a proxy that you already use, you do not need them. See “If you use your own reverse proxy” in this step."
              : "With a proxy that you already use, you do not need them. See “Other ways to serve HTTPS” in the step “Set the options”.",
        },
        PROVIDER(),
      ],
    };
  },
  "run-installer": (guide) =>
    guide === "proxmox"
      ? {
          title: "Run the installer",
          body: [
            "Keep this window open. After the container is ready, the installer shows its address, and then it waits for the ports. Go to the next step while it waits.",
            "It waits for up to 10 minutes for the domain, and then for up to 10 minutes for the site.",
          ],
          device: "computer",
          sees: "The words “On your router, forward ports 80 and 443”, with the address of the container.",
          fixes: [TOKEN(), RUN_AGAIN(), PROVIDER()],
        }
      : {
          title: "Run the installer",
          body: [
            "The installer shows the address of the server early, and then continues. Go to the next step while it runs.",
          ],
          device: "computer",
          sees: "Two DNS records from the installer, with the address of your new server.",
          fixes: [RUN_AGAIN(), PROVIDER()],
        },
  "install-server": lastWords,
};

/** The steps whose text or commands have the domain in them. */
const NEEDS_DOMAIN: readonly InstallStepKind[] = [
  "point-domain",
  "make-keys",
  "set-options",
  "open-ports",
  "run-installer",
  "install-server",
];

export function installStepText(
  kind: InstallStepKind,
  { guide, section, ownDomain }: NonNullable<PlanStep["install"]>
): StepText {
  const range = readingRange(guide, section);
  const action: StepAction | undefined = range && {
    label: "Open the installation guide",
    href: range.href,
  };
  // Only these two pages have the help for DuckDNS.
  const hasDuckDns = guide === "install-script" || guide === "oracle-cloud";
  const same =
    kind === "get-domain" && !hasDuckDns
      ? "the installation guide says what the domain needs."
      : "the same text is in the installation guide.";
  return {
    ...WORDS[kind](guide, ownDomain),
    action,
    install: {
      guide,
      section,
      domain: kind === "get-domain" ? "asks" : NEEDS_DOMAIN.includes(kind) ? "needs" : undefined,
      reading:
        range && `Optional: ${same} Start at “${range.from}”, and stop before “${range.until}”.`,
    },
  };
}
