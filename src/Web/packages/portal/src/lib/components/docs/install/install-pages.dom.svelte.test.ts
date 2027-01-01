import { flushSync, mount, tick, unmount, type Component } from "svelte";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { page } from "$app/state";
import { allowedProps } from "#lib/analytics.js";
import { DOCS_NAV_SECTIONS } from "#lib/data/docs-nav.js";
import { docsSite } from "../site/site.svelte.js";
import { INSTALL_PLACE_IDS, SHARED_GUIDE_IDS, suggestedGuide } from "./guide-ids.js";
import { installSections, sectionHeading } from "./install-guides.svelte.js";

const pages = import.meta.glob<{ default: Component }>(
  [
    "../../../../routes/docs/installation/**/+page.svelte",
    "../../../../content/docs/installation/*.svx",
  ],
  { eager: true }
);
const addresses = Object.keys(pages).map((file) =>
  file
    .replace(/^.*\/docs\//, "/docs/")
    .replace("/+page.svelte", "")
    .replace(".svx", "")
);

let shown: ReturnType<typeof mount> | undefined;
const plausible = vi.fn();

function show(address: string): void {
  const { default: Page } = pages[Object.keys(pages)[addresses.indexOf(address)]];
  Object.assign(page, { url: new URL(address, "https://docs.example.com") });
  history.replaceState(null, "", address);
  shown = mount(Page, { target: document.body });
  flushSync();
}

function close() {
  if (shown) void unmount(shown);
  shown = undefined;
  document.body.innerHTML = "";
}

beforeEach(() => {
  window.plausible = plausible;
  Object.defineProperty(navigator, "clipboard", {
    configurable: true,
    value: { writeText: vi.fn(async () => {}) },
  });
  URL.createObjectURL = () => "blob:file";
  URL.revokeObjectURL = () => {};
});

afterEach(() => {
  close();
  docsSite.clear();
  localStorage.clear();
  plausible.mockClear();
});

const oneLine = (element: Element) => element.textContent!.replace(/\s+/g, " ").trim();
const all = (selector: string) => [...document.querySelectorAll<HTMLElement>(selector)];
const button = (name: string) => all("button").find((el) => oneLine(el).startsWith(name))!;
const code = () => all("pre code").map((el) => el.textContent);

/** The steps that analytics counts, in their order, with the id and the start of the marked text. */
const STEPS: Record<string, [marker: string, id: string, text: string][]> = {
  "install-script": [
    ["1", "step-1", "Step 1: Point your domain at the server"],
    ["2", "step-2", "Step 2: Run the installer"],
    ["3", "step-3", "Step 3: Create your first site"],
    ["next-steps", "", "Next steps"],
  ],
  "docker-compose": [
    ["1", "download", "Step 1: Download the release bundle"],
    ["2", "configure", "Step 2: Make your keys and passwords"],
    ["3", "start", "Step 3: Start the services"],
    ["4", "verify", "Step 4: Verify the installation"],
    ["next-steps", "", "Next steps"],
  ],
  "oracle-cloud": [
    ["1", "step-1", "Step 1: Open Cloud Shell"],
    ["2", "step-2", "Step 2: Run the installer"],
    ["3", "step-3", "Step 3: Add the DNS records"],
    ["4", "step-4", "Step 4: Create your first site"],
    ["next-steps", "", "Next steps"],
  ],
  portainer: [
    ["1", "", "Add the template URL"],
    ["2", "", "Deploy from the template"],
    ["verify", "verify", "Step 3: Open your site"],
    ["next-steps", "", "Next steps"],
  ],
  proxmox: [
    ["1", "step-1-run-the-installer", "Step 1: Run the installer"],
    ["2", "step-2-connect-nocturne-to-the-internet", "Step 2: Connect Nocturne to the internet"],
    ["3", "step-3-create-your-first-site", "Step 3: Create your first site"],
    ["next-steps", "next-steps", "Next steps"],
  ],
  "home-assistant": [
    ["1", "step-1-add-the-repository", "Step 1: Add the repository"],
    ["2", "step-2-set-the-options", "Step 2: Set the options"],
    ["3", "step-3-start-the-app", "Step 3: Start the app"],
    ["4", "step-4-create-your-first-site", "Step 4: Create your first site"],
    ["next-steps", "next-steps", "Next steps"],
  ],
};

describe("the pages of the installation guides", () => {
  it.each(addresses)("have the port of the site only in an address, at %s", (address) => {
    localStorage.setItem("nocturne-docs:install-domain", "sam.test.example:8443");
    docsSite.start();
    show(address);
    // The test of the site names the address that it opens.
    for (const test of all("button")) if (oneLine(test).startsWith("Test ")) test.remove();
    const said = document.body.textContent!.match(/\S*sam\.test\.example\S*/g) ?? [];
    for (const words of said) expect(words.includes(":8443"), words).toBe(/https:/.test(words));
  });

  it("are at the addresses of the sidebar", () => {
    const { items } = DOCS_NAV_SECTIONS.find(({ id }) => id === "installation")!;
    expect([...addresses].sort()).toEqual(items.map(({ href }) => href).sort());
  });

  it.each(Object.entries(STEPS))("mark the steps of %s for analytics", async (id, steps) => {
    show(`/docs/installation/${id}`);
    expect(
      all("[data-install-step]").map((el) => [el.dataset.installStep, el.id, oneLine(el)])
    ).toEqual(steps);
    // A marker that analytics does not know is dropped, and its step is never counted.
    for (const [step] of steps) expect(allowedProps("Install Step", { step })).toEqual({ step });
  });

  it("mark the other way of Portainer", async () => {
    localStorage.setItem("nocturne-docs:install-choices:portainer", '{"deploy":"editor"}');
    show("/docs/installation/portainer");
    expect(all("[data-install-step]").map((el) => el.dataset.installStep)).toEqual([
      "manual",
      "verify",
      "next-steps",
    ]);
  });

  it("report a copied command with its step", async () => {
    show("/docs/installation/install-script");
    all("#step-2 ~ div button")[0].click();
    await tick();
    await vi.waitFor(() =>
      expect(plausible).toHaveBeenCalledWith("Docs Copy", {
        u: `${location.origin}/docs/installation/install-script`,
        props: { kind: "code", step: "2", doc_section: "installation" },
      })
    );
  });

  it.each(SHARED_GUIDE_IDS)("show each shared section of %s, in order", async (id) => {
    for (const [host, duckDns] of [
      ["", false],
      ["example.com", false],
      ["name.duckdns.org", true],
    ] as const) {
      docsSite.set(host);
      show(`/docs/installation/${id}`);
      const sections = installSections(id, {
        host: docsSite.host,
        duckDns,
      });
      const headings = all("h2").map((el) => [el.id, oneLine(el)]);
      expect(headings.slice(0, sections.length), host).toEqual(
        sections.map((section) => [section.id, sectionHeading(section)])
      );
      close();
    }
  });

  it.each(SHARED_GUIDE_IDS)("tell the reader of %s to open the new site at once", async (id) => {
    show(`/docs/installation/${id}`);
    const { id: last } = installSections(id).at(-1)!;
    let text = "";
    for (let el = document.getElementById(last)!.nextElementSibling; el; el = el.nextElementSibling)
      if (el.tagName === "H2") break;
      else text += oneLine(el);
    expect(text).toContain(
      "The first person who opens the address of a new server can create the owner"
    );
  });

  it("have the domain of the reader in the commands", async () => {
    docsSite.set("example.org");
    show("/docs/installation/install-script");
    expect(code()).toContain(
      "curl -fsSL https://github.com/nightscout/nocturne/releases/latest/download/install.sh -o install.sh\nsudo BASE_DOMAIN=example.org bash install.sh"
    );
    close();
    show("/docs/installation/oracle-cloud");
    expect(code()).toContain(
      "BASE_DOMAIN=example.org bash <(curl -fsSL https://github.com/nightscout/nocturne/releases/latest/download/oracle-cloud-install.sh)"
    );
  });
});

/** Each section with an address that a link can have, and words that only its own text has. */
const SECTIONS: Record<string, [id: string, heading: string, words: string][]> = {
  "install-script": [
    ["before-you-start", "Before you start", "The server must use systemd."],
    ["duckdns", "No domain yet? Get one from DuckDNS", "Copy the token shown at the top"],
    ["step-1", "Step 1: Point your domain at the server", "Create two A records"],
    [
      "step-2",
      "Step 2: Run the installer",
      "sudo BASE_DOMAIN=nocturne.example.com bash install.sh",
    ],
    ["step-3", "Step 3: Create your first site", "When the script prints Done"],
  ],
  "oracle-cloud": [
    ["before-you-start", "What you need", "becomes your home region"],
    ["duckdns", "No domain yet? Get one from DuckDNS", "Copy the token shown at the top"],
    ["keep-free", "Before you start: keeping it free", "that it judges idle for seven days"],
    ["step-1", "Step 1: Open Cloud Shell", "select the terminal icon"],
    ["step-2", "Step 2: Run the installer", "oracle-cloud-install.sh"],
    ["step-3", "Step 3: Add the DNS records", "Create two A records"],
    ["step-4", "Step 4: Create your first site", "When the script prints Done"],
  ],
  portainer: [
    ["before-you-start", "Before you start", "A running Portainer instance"],
    ["keys", "Step 1: Make your keys and passwords", "The values do not leave your browser."],
    ["deploy", "Step 2: Deploy in Portainer", "Fill in the configuration form."],
    ["verify", "Step 3: Open your site", "all containers show as Running"],
  ],
  proxmox: [
    ["before-you-start", "Before you start", "Proxmox VE 8.1 or newer"],
    ["step-1-run-the-installer", "Step 1: Run the installer", "proxmox-install.sh"],
    [
      "step-2-connect-nocturne-to-the-internet",
      "Step 2: Connect Nocturne to the internet",
      "make a DHCP reservation",
    ],
    ["step-3-create-your-first-site", "Step 3: Create your first site", "The setup page opens."],
  ],
  "home-assistant": [
    ["before-you-start", "Before you start", "approximately 1.5 GB of memory"],
    ["step-1-add-the-repository", "Step 1: Add the repository", "nocturne#home-assistant"],
    ["step-2-set-the-options", "Step 2: Set the options", "lets_encrypt"],
    ["step-3-start-the-app", "Step 3: Start the app", "instance-key.txt"],
    ["step-4-create-your-first-site", "Step 4: Create your first site", "The setup page opens."],
  ],
};

it.each(Object.entries(SECTIONS))("%s has its own text at each address", (id, sections) => {
  show(`/docs/installation/${id}`);
  for (const [anchor, heading, words] of sections) {
    const start = document.getElementById(anchor)!;
    expect(oneLine(start)).toBe(heading);
    let own = "";
    for (let el = start.nextElementSibling; el && el.tagName !== "H2"; el = el.nextElementSibling)
      own += ` ${oneLine(el)}`;
    expect(own, anchor).toContain(words);
  }
});

it("says all that comes after the installation on the page of Oracle Cloud", () => {
  show("/docs/installation/oracle-cloud");
  const page = oneLine(document.body);
  expect(page).toContain("Download the SSH key the script created.");
  expect(page).toContain("As a last resort only");
  expect(page).toContain("To remove everything");
});

it("says on the install script page how to connect: the console first, and then ssh", () => {
  show("/docs/installation/install-script");
  const help = all("details").find((el) =>
    oneLine(el).startsWith("How to connect to your server")
  )!;
  const words = oneLine(help);
  expect(words.indexOf("console of your hosting company")).toBeGreaterThan(0);
  expect(words.indexOf("ssh root@")).toBeGreaterThan(
    words.indexOf("console of your hosting company")
  );
  for (const line of [
    "Windows: Open the Start menu, type PowerShell",
    "Mac: Press Cmd + Space, type Terminal",
    "Linux: Open the list of apps, type Terminal",
  ]) {
    expect(words).toContain(line);
  }
  expect(help.querySelector("[role=radio]")).toBeNull();
});

it("says which computer can run the commands of the Kubernetes guide", () => {
  show("/docs/installation/kubernetes");
  expect(oneLine(document.body)).toContain("On Windows, run the commands in WSL.");
});

it("asks for a secret only after the command runs", () => {
  show("/docs/installation/kubernetes");
  expect(oneLine(document.body)).toContain(
    "Paste this command, and press Enter. Wait until the terminal says Database password."
  );
  expect(code()).toContain("printf 'Database password: '; read -rs ADMIN_PASSWORD; echo");
  close();
  show("/docs/installation/install-script");
  const page = oneLine(document.body);
  expect(page).toContain("Wait until it asks for the password. Then type the password");
  expect(page).toContain("Paste the commands, and press Enter.");
  expect(page).toContain("Wait for that before you paste the token.");
  expect(page).toContain("The password does not show while you type it.");
  close();
  show("/docs/installation/oracle-cloud");
  expect(oneLine(document.body)).toContain("After you paste it, press Enter.");
  expect(oneLine(document.body)).toContain("Wait for that before you paste the token.");
  for (const id of ["docker-compose", "portainer"]) {
    close();
    show(`/docs/installation/${id}`);
    expect(oneLine(document.body), id).toMatch(
      /When psql asks for the password, type the value of POSTGRES_PASSWORD from [^.]*(\.env)?, and press Enter\./
    );
  }
});

it("says which types of Home Assistant can install the app", () => {
  show("/docs/installation/home-assistant");
  expect(oneLine(document.body)).toContain("Home Assistant Core cannot install apps.");
});

describe("the keys that a page makes", () => {
  it.each(["portainer", "docker-compose"])(
    "go to the file, and never to a link, the storage or analytics: %s",
    async (id) => {
      docsSite.set("example.com");
      show(`/docs/installation/${id}`);
      button("Download nocturne-keys").click();
      flushSync();
      document.getElementById("env-saved")!.click();
      flushSync();
      const keys = code()
        .join("\n")
        .match(/\b[0-9a-f]{48,64}\b/g)!;
      expect(new Set(keys).size).toBeGreaterThanOrEqual(6);
      for (const copy of all("button").filter((el) =>
        /^Copy/.test(oneLine(el) || el.getAttribute("aria-label")!)
      )) {
        copy.click();
        await tick();
      }
      await vi.waitFor(() => expect(plausible).toHaveBeenCalled());
      const links = all("a").map((el) => el.getAttribute("href"));
      const seen = JSON.stringify([
        links,
        { ...localStorage },
        plausible.mock.calls,
        document.cookie,
      ]);
      for (const key of keys) expect(seen).not.toContain(key);
      expect(
        vi.mocked(navigator.clipboard.writeText).mock.calls.some(([text]) => text.includes(keys[0]))
      ).toBe(true);
    }
  );
});

describe("the example of the DuckDNS help", () => {
  it("is not a domain of the reader", () => {
    for (const example of ["yourname.duckdns.org", "https://Nocturne.yourname.duckdns.org/"]) {
      docsSite.set(example);
      expect(docsSite.host, example).toBeNull();
    }
    docsSite.set("nocturne.myname.duckdns.org");
    expect(docsSite.host).toBe("nocturne.myname.duckdns.org");
  });
});

describe("the helper on the installation page", () => {
  it("suggests the guide for each place, and reports it as the list does", async () => {
    show("/docs/installation");
    const cards = all("[role=radio]");
    expect(cards).toHaveLength(INSTALL_PLACE_IDS.length);
    for (const [index, place] of INSTALL_PLACE_IDS.entries()) {
      cards[index].click();
      flushSync();
      await tick();
      const link = all("[aria-live] a")[0];
      const guide = suggestedGuide(place);
      expect(link.getAttribute("href")).toBe(`/docs/installation/${guide}`);
      link.addEventListener("click", (event) => event.preventDefault());
      link.click();
      expect(plausible).toHaveBeenLastCalledWith(
        "Install Platform",
        expect.objectContaining({ props: { platform: guide } })
      );
    }
  });
});
