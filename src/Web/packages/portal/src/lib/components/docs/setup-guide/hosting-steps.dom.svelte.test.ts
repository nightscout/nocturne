import { readdirSync, readFileSync } from "node:fs";
import { resolve } from "node:path";
import { flushSync, tick } from "svelte";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { goto } from "$app/navigation";
import { INSTALL_PLACE_IDS, suggestedGuide } from "#lib/components/docs/install/guide-ids.js";
import {
  installSections,
  readingRange,
  sectionHeading,
} from "#lib/components/docs/install/install-guides.svelte.js";
import { docsSite } from "#lib/components/docs/site/site.svelte.js";
import {
  close,
  control,
  isOff,
  opened,
  press,
  show,
  text,
  type,
} from "#lib/test-stubs/guide-screen.js";
import { guide } from "./guide.svelte.js";
import OnePage from "./OnePage.svelte";
import { planFor, type PlanStep } from "./plan.js";
import { PRODUCTS, product, type ProductId, type StepKind } from "./products.js";
import StepScreen from "./StepScreen.svelte";
import { stepText } from "./steps.svelte.js";

const plausible = vi.fn();
const all = (selector: string) => [...document.querySelectorAll<HTMLElement>(selector)];
const headings = () => all("article h2").map((el) => el.textContent!.replace(/\s+/g, " ").trim());
const stepOf = (kind: StepKind) =>
  guide.plan.chapters.flatMap(({ steps }) => steps).find((step) => step.kind === kind)!;

async function showStep(kind: StepKind) {
  show(StepScreen, { place: guide.find(stepOf(kind).id)!, stuck: false });
  if (kind === "open-site") return;
  await vi.waitFor(() => {
    flushSync();
    expect(document.querySelector("[role=status]")).toBeNull();
  });
  // The sections start after they are on the screen, and then show what they made.
  flushSync();
  await tick();
}

beforeEach(() => {
  window.plausible = plausible;
  URL.createObjectURL = () => "blob:file";
  URL.revokeObjectURL = () => {};
  Object.defineProperty(navigator, "clipboard", {
    configurable: true,
    value: { writeText: vi.fn(async () => {}) },
  });
  guide.clear();
  guide.answer("glucose", ["dexcom-g7"]);
  guide.answer("hosting", ["self-hosted"]);
});

afterEach(() => {
  close();
  guide.clear();
  localStorage.clear();
  vi.mocked(goto).mockClear();
  plausible.mockClear();
});

describe.each(INSTALL_PLACE_IDS)("an own site on %s", (place) => {
  const id = suggestedGuide(place);
  const sections = (part: string) =>
    installSections(id)
      .filter((section) => section.part === part)
      .map(sectionHeading);

  beforeEach(() => guide.answer("server", [place]));

  it("has each section of the guide on a screen, and says where to stop on its page", async () => {
    for (const [kind, part] of [
      ["get-domain", "domain"],
      ["install-server", "server"],
    ] as const) {
      if (part === "server") docsSite.set("example.com");
      await showStep(kind);
      expect(headings(), kind).toEqual(sections(part));
      const { href, until } = readingRange(id, part);
      expect(control("Open the installation guide")?.getAttribute("href")).toBe(href);
      expect(text()).toContain(`stop before “${until}”`);
    }
  });

  it("waits for the domain, and never names a menu that the screen does not have", async () => {
    await showStep("get-domain");
    expect(text()).not.toContain("docs menu");
    await showStep("install-server");
    expect(headings()).toEqual([]);
    await type("#docs-site", "example.com");
    expect(headings()).toEqual(sections("server"));
    expect(text()).not.toContain("docs menu");
  });

  it("does not link to an anchor, which would leave the screen, or away from its keys", async () => {
    docsSite.set("name.duckdns.org");
    for (const kind of ["get-domain", "install-server"] as const) {
      await showStep(kind);
      expect(all("article a[href^='#']")).toEqual([]);
      for (const link of all("article a")) {
        link.addEventListener("click", (event) => event.preventDefault());
        link.click();
        expect(link.getAttribute("target")).toBe("_blank");
      }
    }
  });
});

describe("a command", () => {
  it("has the domain, and is copied without it in analytics", async () => {
    docsSite.set("example.org");
    await showStep("install-server");
    expect(text()).toContain("sudo BASE_DOMAIN=example.org bash install.sh");
    all("article button[aria-label='Copy to clipboard']")[0].click();
    await vi.waitFor(() => expect(plausible).toHaveBeenCalled());
    expect(navigator.clipboard.writeText).toHaveBeenCalledWith(
      expect.stringContaining("example.org")
    );
    expect(JSON.stringify(plausible.mock.calls)).not.toContain("example.org");
  });
});

describe("the keys of Portainer", () => {
  const KEY = /\b[0-9a-f]{48,64}\b/g;
  const keys = () => all("pre code").flatMap((el) => el.textContent!.match(KEY) ?? []);

  async function makeKeys() {
    guide.answer("server", ["portainer"]);
    docsSite.set("example.com");
    await showStep("install-server");
    await press("Download nocturne-keys");
    document.getElementById("env-saved")!.click();
    flushSync();
    return keys();
  }

  it("fill the form, and stay when the person comes back to the screen", async () => {
    const made = await makeKeys();
    expect(new Set(made).size).toBeGreaterThanOrEqual(6);
    const field = () => all("article li").find((el) => el.textContent!.includes("Instance key"))!;
    const shown = field().textContent!.match(KEY)![0];
    expect(made).toContain(shown);
    await showStep("get-domain");
    await showStep("install-server");
    expect(keys()).toEqual(made);
    expect(field().textContent).toContain(shown);

    await type("#docs-site", "other.example.com");
    expect(all("pre code")[0].textContent).toContain("BASE_DOMAIN=other.example.com");
    expect(keys()).toEqual(made);
    // The saved file has the old domain.
    expect(field().textContent).not.toMatch(KEY);
  });

  it("do not load again when the plan changes", async () => {
    await makeKeys();
    const section = document.querySelector("article")!;
    guide.finish(stepOf("get-domain"));
    guide.answer("who", ["caregiver"]);
    guide.call("Sam");
    flushSync();
    await tick();
    expect(document.querySelector("article")).toBe(section);
  });

  it("are new after the plan is cleared", async () => {
    const made = await makeKeys();
    guide.clear();
    guide.answer("hosting", ["self-hosted"]);
    expect(await makeKeys()).not.toContain(made[0]);
  });

  it("never go to a link, the storage, analytics or the page to print", async () => {
    const made = await makeKeys();
    for (const copy of all("article button[aria-label^='Copy']")) copy.click();
    all("[role=radio]")[1].click();
    flushSync();
    await tick();
    vi.mocked(navigator.clipboard.writeText).mockClear();
    await press("Copy the file");
    await vi.waitFor(() =>
      expect(navigator.clipboard.writeText).toHaveBeenLastCalledWith(
        expect.stringContaining(made[0])
      )
    );
    await vi.waitFor(() => expect(plausible).toHaveBeenCalled());
    // The steps of a page are counted on that page only.
    expect(all("[data-install-step]")).toEqual([]);
    await press("I see this");
    const links = all("a").map((el) => el.getAttribute("href"));
    show(OnePage, {});
    const seen = JSON.stringify([
      links,
      { ...localStorage },
      plausible.mock.calls,
      vi.mocked(goto).mock.calls,
      document.body.innerHTML,
    ]);
    for (const key of made) expect(seen).not.toContain(key);
  });
});

describe("the field for the domain", () => {
  it("keeps what the person types while the steps load", async () => {
    guide.answer("server", ["home-assistant"]);
    show(StepScreen, { place: guide.find(stepOf("get-domain").id)!, stuck: false });
    await type("#docs-site", "nocturne.");
    await vi.waitFor(() => {
      flushSync();
      expect(headings()).not.toEqual([]);
    });
    await tick();
    expect(docsSite.input).toBe("nocturne.");
    // A part of the name is a valid domain, and the help for the name stays.
    await type("#docs-site", "nocturne.yo");
    expect(docsSite.host).toBe("nocturne.yo");
    expect(text()).toContain("nocturne.yourname.duckdns.org");
  });
});

describe("the new site", () => {
  it("needs a new installation on another server, and keeps the domain", () => {
    guide.answer("server", ["linux"]);
    guide.finish(stepOf("get-domain"));
    guide.finish(stepOf("install-server"));
    guide.answer("server", ["portainer"]);
    expect(guide.isDone(stepOf("get-domain"))).toBe(true);
    expect(guide.isDone(stepOf("install-server"))).toBe(false);
  });

  it("opens directly after the installation, because the first person can claim it", async () => {
    docsSite.set("example.com");
    await showStep("install-server");
    expect(text()).toContain("The first person who opens it can create the owner account.");
    await press("I see this");
    expect(opened()).toEqual([`step/${stepOf("open-site").id}`]);
    await showStep("open-site");
    expect(text()).toContain("Do this now.");
    expect(control("Open my site")?.getAttribute("href")).toBe(
      "https://example.com/setup#plan=dexcom"
    );
  });

  it("does not hurry a person whose provider makes the site", async () => {
    guide.answer("hosting", ["hosted"]);
    await showStep("open-site");
    expect(text()).not.toContain("Do this now.");
  });
});

describe("alerts in a chat app", () => {
  const ALERT_IDS = PRODUCTS.filter(({ role }) => role === "alert").map(({ id }) => id);
  const chapters = (products: ProductId[], hosting: "hosted" | "self-hosted" = "self-hosted") =>
    planFor({ start: "new", hosting, sensor: "dexcom-g7", products }).chapters;
  const kinds = (...about: Parameters<typeof chapters>) =>
    chapters(...about)
      .find(({ id }) => id === "alerts")!
      .steps.map(({ kind }) => kind);
  const setUp = (id: ProductId) => {
    const step: PlanStep = { id: `${id}/set-up-on-server`, kind: "set-up-on-server", product: id };
    return stepText(step, "server", { asker: { self: true, name: "" } });
  };

  it("offer Nocturne Relay only for what the bot can send through it", () => {
    const platforms = resolve(import.meta.dirname, "../../../../../../bot/src/platforms");
    const relayed = readdirSync(platforms)
      .filter((file) =>
        readFileSync(resolve(platforms, file), "utf8").includes("createRelayAdapter:")
      )
      .map((file) => file.replace(".ts", ""));
    expect(relayed.length).toBeGreaterThan(0);
    expect(ALERT_IDS.filter((id) => product(id).relay)).toEqual(relayed);
    for (const id of ALERT_IDS.filter((alert) => product(alert).ownerSetsUp)) {
      expect(setUp(id).ways?.length, id).toBe(relayed.includes(id) ? 2 : undefined);
      expect(setUp(id).action === undefined, id).toBe(relayed.includes(id));
    }
  });

  it("have a channel without the relay before the one that can use it", () => {
    expect(kinds(["discord"])).toEqual([
      "keep-device-alarms",
      "make-alert-rule",
      "add-channel-without-relay",
      "link-chat-account",
      "add-channel",
      "test-rule",
    ]);
    // A provider decides itself how its bot sends.
    expect(kinds(["discord"], "hosted")).not.toContain("add-channel-without-relay");
    expect(kinds(["telegram", "email"])).not.toContain("add-channel-without-relay");
  });

  it("show the two ways side by side, with one field for the address", async () => {
    const [chapter] = chapters(["discord"]).filter(({ id }) => id === "server");
    show(StepScreen, { place: { chapter, step: chapter.steps[0], index: 0 }, stuck: false });
    expect(all("li h2").map((el) => el.textContent)).toEqual(["Your own bot", "Nocturne Relay"]);
    expect(all("#docs-site")).toHaveLength(1);
    expect(control("Open the Discord guide")?.getAttribute("href")).toBe("/docs/bots/discord");
    expect(isOff("Open the integrations")).toBe(true);
    await type("#docs-site", "example.com");
    expect(control("Open the integrations")?.getAttribute("href")).toBe(
      "https://example.com/settings/admin?tab=integrations"
    );
  });
});
