import { flushSync, mount, tick, unmount, type Component } from "svelte";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { page } from "$app/state";
import { allowedProps } from "#lib/analytics.js";
import { DOCS_NAV_SECTIONS } from "#lib/data/docs-nav.js";
import { docsSite } from "../site/site.svelte.js";
import { INSTALL_PLACE_IDS, SHARED_GUIDE_IDS, suggestedGuide } from "./guide-ids.js";
import { installSections, readingRange, sectionHeading } from "./install-guides.svelte.js";

const pages = import.meta.glob<{ default: Component }>([
  "../../../../routes/docs/installation/**/+page.svelte",
  "../../../../content/docs/installation/*.svx",
]);
const addresses = Object.keys(pages).map((file) =>
  file
    .replace(/^.*\/docs\//, "/docs/")
    .replace("/+page.svelte", "")
    .replace(".svx", "")
);

let shown: ReturnType<typeof mount> | undefined;
const plausible = vi.fn();

async function show(address: string): Promise<void> {
  const { default: Page } = await pages[Object.keys(pages)[addresses.indexOf(address)]]();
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
  it("are at the addresses of the sidebar", () => {
    const { items } = DOCS_NAV_SECTIONS.find(({ id }) => id === "installation")!;
    expect([...addresses].sort()).toEqual(items.map(({ href }) => href).sort());
  });

  it.each(Object.entries(STEPS))("mark the steps of %s for analytics", async (id, steps) => {
    await show(`/docs/installation/${id}`);
    expect(
      all("[data-install-step]").map((el) => [el.dataset.installStep, el.id, oneLine(el)])
    ).toEqual(steps);
    // A marker that analytics does not know is dropped, and its step is never counted.
    for (const [step] of steps) expect(allowedProps("Install Step", { step })).toEqual({ step });
  });

  it("mark the other way of Portainer", async () => {
    localStorage.setItem("nocturne-docs:install-choices:portainer", '{"deploy":"editor"}');
    await show("/docs/installation/portainer");
    expect(all("[data-install-step]").map((el) => el.dataset.installStep)).toEqual([
      "manual",
      "verify",
      "next-steps",
    ]);
  });

  it("report a copied command with its step", async () => {
    await show("/docs/installation/install-script");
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
    for (const host of ["", "example.com", "name.duckdns.org"]) {
      docsSite.set(host);
      await show(`/docs/installation/${id}`);
      const sections = installSections(id, {
        host: docsSite.host,
        duckDns: host.endsWith("duckdns.org"),
      }).filter(({ onlyInSetupGuide }) => !onlyInSetupGuide);
      const headings = all("h2").map((el) => [el.id, oneLine(el)]);
      expect(headings.slice(0, sections.length), host).toEqual(
        sections.map((section) => [section.id, sectionHeading(section)])
      );
      close();
    }
  });

  it.each(SHARED_GUIDE_IDS)("tell the reader of %s to open the new site at once", async (id) => {
    await show(`/docs/installation/${id}`);
    const { id: last } = installSections(id).findLast(({ part }) => part === "site")!;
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
    await show("/docs/installation/install-script");
    expect(code()).toContain(
      "curl -fsSL https://github.com/nightscout/nocturne/releases/latest/download/install.sh -o install.sh\nsudo BASE_DOMAIN=example.org bash install.sh"
    );
    close();
    await show("/docs/installation/oracle-cloud");
    expect(code()).toContain(
      "BASE_DOMAIN=example.org bash <(curl -fsSL https://github.com/nightscout/nocturne/releases/latest/download/oracle-cloud-install.sh)"
    );
  });
});

describe("where to stop reading", () => {
  it.each(SHARED_GUIDE_IDS)("names headings that %s has, in order", async (id) => {
    await show(`/docs/installation/${id}`);
    const headings = all("h2").map(oneLine);
    const domain = readingRange(id, "domain");
    const server = readingRange(id, "server");
    const places = [domain.from, domain.until, server.until].map((name) => headings.indexOf(name));
    expect(places).not.toContain(-1);
    expect(places).toEqual([...places].sort((a, b) => a - b));
    expect(domain.until).toBe(server.from);
    expect(domain.href).toBe(`/docs/installation/${id}`);
    const [address, anchor] = server.href.split("#");
    expect(address).toBe(domain.href);
    expect(oneLine(document.getElementById(anchor)!)).toBe(server.from);
  });
});

describe("the keys that a page makes", () => {
  it.each(["portainer", "docker-compose"])(
    "go to the file, and never to a link, the storage or analytics: %s",
    async (id) => {
      docsSite.set("example.com");
      await show(`/docs/installation/${id}`);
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

describe("the helper on the installation page", () => {
  it("suggests the guide for each place, and reports it as the list does", async () => {
    await show("/docs/installation");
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
