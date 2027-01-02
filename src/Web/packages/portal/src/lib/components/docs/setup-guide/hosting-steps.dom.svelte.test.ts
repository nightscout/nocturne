import { readdirSync, readFileSync } from "node:fs";
import { resolve } from "node:path";
import { flushSync, tick, type Component } from "svelte";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { goto } from "$app/navigation";
import { INSTALL_PLACE_IDS } from "#lib/components/docs/install/guide-ids.js";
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
import PlanMap from "./PlanMap.svelte";
import QuestionScreen from "./QuestionScreen.svelte";
import { planFor, type PlanStep } from "./plan.js";
import { PRODUCTS, product, type ProductId, type StepKind } from "./products.js";
import StepScreen from "./StepScreen.svelte";
import { stepText } from "./steps.svelte.js";

const plausible = vi.fn();
const all = (selector: string) => [...document.querySelectorAll<HTMLElement>(selector)];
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

const installKinds = () =>
  guide.plan.chapters.find(({ id }) => id === "get-ready")!.steps.filter(({ install }) => install);

describe.each(INSTALL_PLACE_IDS)("an own site on %s", (place) => {
  beforeEach(() => guide.answer("server", [place]));

  it("has one action and one sign of its own on each screen", async () => {
    for (const host of ["name.duckdns.org", "example.com"]) {
      docsSite.set(host);
      const steps = installKinds();
      const texts = steps.map((step) => stepText(step, "get-ready", guide.stepReader));
      expect(new Set(texts.map(({ title }) => title)).size, host).toBe(steps.length);
      expect(new Set(texts.map(({ sees }) => sees)).size, host).toBe(steps.length);
      for (const [index, step] of steps.entries()) {
        await showStep(step.kind);
        expect(all("article"), step.id).toHaveLength(1);
        expect(document.querySelector("article")!.textContent!.trim().length).toBeGreaterThan(40);
        expect(text()).toContain(texts[index].sees);
      }
    }
  });

  it("never shows the step numbers of the page of the guide", async () => {
    for (const host of ["name.duckdns.org", "example.com"]) {
      docsSite.set(host);
      for (const { kind } of installKinds()) {
        await showStep(kind);
        const own = document.querySelector("article")!.textContent!.replace(/\s+/g, " ");
        expect(own, kind).not.toMatch(/\bStep \d/);
        expect(own, kind).not.toContain("undefined");
        // A step that the text names is in the plan.
        const names = [...own.matchAll(/ in “([^”]+)”/g)].map(([, name]) => name);
        const titles = installKinds().map(
          (step) => stepText(step, "get-ready", guide.stepReader).title
        );
        for (const name of names) expect(titles, kind).toContain(name);
      }
    }
  });

  it("has all of its text on the screen, and sends nobody to another guide", async () => {
    for (const host of ["name.duckdns.org", "example.com"]) {
      docsSite.set(host);
      for (const { kind } of installKinds()) {
        await showStep(kind);
        const links = all("a").map((el) => el.getAttribute("href") ?? "");
        expect(
          links.filter((href) => href.includes("/docs/")),
          kind
        ).toEqual([]);
        expect(text(), kind).not.toMatch(/installation guide|stop before/i);
      }
    }
  });

  it("has one list of what a person needs, on its first screen", async () => {
    docsSite.set("example.com");
    const lists: string[] = [];
    for (const { kind } of installKinds()) {
      await showStep(kind);
      const here = all("h2, h3").filter((el) => el.textContent!.trim() === "What you need");
      lists.push(...here.map(() => kind));
    }
    expect(lists).toEqual([installKinds()[0].kind]);
    // The plan does not have a second one for the server.
    show(PlanMap, {});
    expect(text()).not.toMatch(/A server where you can install software|A payment card for/);
  });

  it("asks for the domain on one screen, and sends the others there without one", async () => {
    for (const { kind } of installKinds()) {
      await showStep(kind);
      expect(all("#docs-site"), kind).toHaveLength(kind === "get-domain" ? 1 : 0);
      expect(text()).not.toContain("docs menu");
    }
    await showStep("install-server");
    expect(all("article")).toEqual([]);
    await press("Enter your domain");
    expect(opened()).toEqual(["step/self-hosted/get-domain"]);
  });

  it("does not hurry a person to say that it works before the domain is there", async () => {
    const isMain = () => control("I see this")!.className.includes("bg-primary");
    await showStep("get-domain");
    expect(isMain()).toBe(false);
    await type("#docs-site", "name.duckdns.org");
    expect(isMain()).toBe(true);
    await showStep("install-server");
    expect(isMain()).toBe(true);
    docsSite.clear();
    await showStep("install-server");
    expect(isMain()).toBe(false);
  });

  it("offers a provider to a person who gives up at the last step", async () => {
    const { fixes } = stepText(stepOf("install-server"), "get-ready", guide.stepReader);
    expect(fixes.at(-1)!.fix).toContain("A provider can run Nocturne for you.");
  });

  it("does not link to an anchor, which would leave the screen, or away from its keys", async () => {
    docsSite.set("name.duckdns.org");
    for (const { kind } of installKinds()) {
      await showStep(kind);
      expect(all("article a[href^='#']")).toEqual([]);
      for (const link of all("article a")) {
        link.addEventListener("click", (event) => event.preventDefault());
        link.click();
        expect(link.getAttribute("target")).toBe("_blank");
      }
    }
  });

  it("says the cost, the time and the delay before the person starts", () => {
    const { facts } = guide.question("server").options.find((option) => option.id === place)!;
    expect(facts!.map((fact) => fact.split(":")[0])).toEqual(["Cost", "Time", "Delay", "Later"]);
    expect(facts![1]).toContain("The steps before it take longer.");
    guide.reachMap();
    show(PlanMap, {});
    // The preparation is the next part of the plan.
    expect(all("[data-facts] p").map((el) => el.textContent)).toEqual(facts);
  });

  it("says on the plan that the server needs a domain name, until it has one", () => {
    guide.reachMap();
    const domain = () => {
      show(PlanMap, {});
      return all("[data-domain]").map((el) => el.textContent!.replace(/\s+/g, " ").trim());
    };
    expect(domain()).toEqual([
      "Your server also needs a domain name. A free one is sufficient. The first server step has the full list.",
    ]);
    guide.finish(stepOf("get-domain"));
    expect(domain()).toEqual([]);
  });
});

/** Words that only the correct section has, for each step with an own domain. */
const OWN_TEXT: Record<string, Record<string, string>> = {
  linux: {
    "check-server": "must use systemd",
    "point-domain": "Create two A records",
    "connect-to-server": "ssh root@",
    "install-server": "bash install.sh",
  },
  "oracle-cloud": {
    "create-oracle-account": "becomes your home region",
    "keep-free": "it judges idle for seven days",
    "open-cloud-shell": "select the terminal icon",
    "run-installer": "oracle-cloud-install.sh",
    "install-server": "Create two A records",
  },
  proxmox: {
    "check-server": "Proxmox VE 8.1 or newer",
    "run-installer": "proxmox-install.sh",
    "open-ports": "make a DHCP reservation",
    "install-server": "proxmox-install.sh",
  },
  portainer: {
    "check-server": "A running Portainer instance",
    "make-keys": "Download nocturne-keys",
    "add-template": "templates.json",
    "install-server": "Fill in the configuration form",
  },
  "home-assistant": {
    "check-server": "approximately 1.5 GB of memory",
    "add-repository": "nocturne#home-assistant",
    "set-options": "select lets_encrypt",
    "open-ports": "forward ports 80 and 443",
    "install-server": "instance-key.txt",
  },
};

it.each(Object.entries(OWN_TEXT))(
  "shows the correct text on each step of %s",
  async (place, own) => {
    guide.answer("server", [place]);
    docsSite.set("example.com");
    const kinds = installKinds().map(({ kind }) => kind);
    const [first, ...rest] = Object.keys(own);
    expect(kinds).toEqual([first, "get-domain", ...rest]);
    for (const kind of kinds.filter((other) => other !== "get-domain")) {
      await showStep(kind);
      const shown = document.querySelector("article")!.textContent!.replace(/\s+/g, " ");
      expect(shown, kind).toContain(own[kind]);
    }
  }
);

it("keeps the details that a step does not need, closed", async () => {
  guide.answer("server", ["home-assistant"]);
  docsSite.set("example.com");
  await showStep("set-options");
  const more = all("article details").find((el) =>
    el.textContent!.startsWith("Other ways to serve HTTPS")
  )!;
  expect(more.hasAttribute("open")).toBe(false);
  expect(more.textContent).toContain("A reverse proxy");
  expect(more.textContent).toContain("certificate_files");
});

it("says where to type the commands of the installer, before anything else", () => {
  guide.answer("server", ["linux"]);
  const { body, device } = stepText(stepOf("install-server"), "get-ready", guide.stepReader);
  expect(device).toBe("server");
  expect(body[0]).toBe("Type the commands in the window that is connected to the server.");
});

it("puts the Oracle account in a step of its own, before anything on the server", () => {
  guide.answer("server", ["oracle-cloud"]);
  const kinds = installKinds().map(({ kind }) => kind);
  expect(kinds.slice(0, 3)).toEqual(["create-oracle-account", "get-domain", "keep-free"]);
  const { body, sees } = stepText(stepOf("create-oracle-account"), "get-ready", guide.stepReader);
  expect(body.join(" ")).toMatch(/card.*region.*cannot change/s);
  expect(sees).toContain("Oracle Cloud console");
});

it("says what each way to host costs, and whose job the updates and the backups are", () => {
  const [hosted, own] = guide.question("hosting").options.map(({ facts }) => facts!.join(" "));
  expect(hosted).toMatch(/^Cost: .*nocturne\.run does the updates and the backups/);
  expect(own).toMatch(/^Cost: .*updates itself.*Home Assistant, you install each update.*backups/);
});

it("says that Nocturne updates itself only where Watchtower does it", () => {
  const deploy = resolve(import.meta.dirname, "../../../../../../../../../deploy");
  const file = (name: string) => readFileSync(resolve(deploy, name), "utf8");
  /** A daily check of the images of Nocturne, which name no version. */
  const updates = (bundle: string) => {
    const compose = file(`${bundle}/docker-compose.yaml`);
    const env = file(`${bundle}/.env.example`);
    return (
      /image: ".*\/watchtower:/.test(compose) &&
      env.includes("WATCHTOWER_POLL_INTERVAL=86400") &&
      /^NOCTURNE_API_IMAGE=.*:latest$/m.test(env) &&
      /^NOCTURNE_WEB_IMAGE=.*:latest$/m.test(env) &&
      // Watchtower looks only at a service with its label.
      ["nocturne-api", "nocturne-web"].every((name) =>
        new RegExp(`^  ${name}:\\n(?:(?!^  \\S).*\\n)*?.*watchtower\\.enable: "true"`, "m").test(
          compose
        )
      )
    );
  };
  const later = (place: string) =>
    guide
      .question("server")
      .options.find(({ id }) => id === place)!
      .facts!.at(-1);
  expect(updates("docker-compose") && updates("portainer")).toBe(true);
  // These installers start the release bundle for Docker Compose.
  for (const installer of [
    "install/install",
    "oracle-cloud/oracle-cloud-install",
    "proxmox/proxmox-install",
  ]) {
    expect(file(`${installer}.sh`), installer).toContain("docker compose up -d");
    expect(file(`${installer}.sh`), installer).toContain("releases/");
  }
  for (const place of ["linux", "oracle-cloud", "proxmox", "portainer"]) {
    expect(later(place), place).toMatch(
      /^Later: Nocturne updates itself\. The backups .* your job/
    );
  }
  expect(file("home-assistant/nocturne/Dockerfile")).not.toMatch(/watchtower/i);
  expect(later("home-assistant")).toMatch(/^Later: you install each update/);
});

it.each(["home-assistant", "proxmox"])(
  "has no DNS records on %s for a person with a DuckDNS name",
  async (place) => {
    guide.answer("server", [place]);
    for (const [host, count] of [
      ["name.duckdns.org", 0],
      ["example.com", 1],
    ] as const) {
      docsSite.set(host);
      await showStep("open-ports");
      const records = all("article pre code").filter((el) =>
        el.textContent!.includes(`*.${host}    A   <your public`)
      );
      expect(records, host).toHaveLength(count);
      expect(/records/.test(document.querySelector("article")!.textContent!), host).toBe(count > 0);
      const { sees } = stepText(stepOf("open-ports"), "get-ready", guide.stepReader);
      expect(sees.includes("records"), host).toBe(count > 0);
    }
  }
);

it("has the command of Proxmox on both of its steps, and only the short answers open", async () => {
  guide.answer("server", ["proxmox"]);
  docsSite.set("name.duckdns.org");
  for (const kind of ["run-installer", "install-server"] as const) {
    await showStep(kind);
    expect(document.querySelector("article pre code")!.textContent).toContain("proxmox-install.sh");
  }
  await showStep("run-installer");
  const article = document.querySelector("article")!.cloneNode(true) as HTMLElement;
  for (const more of article.querySelectorAll("details")) more.remove();
  expect(article.textContent).toContain("name.duckdns.org");
  expect(article.textContent).toContain("DuckDNS token");
  expect(article.textContent).not.toContain("VLAN");
  docsSite.set("example.com");
  await showStep("run-installer");
  const answers = all("article > ol, article ol")[0].textContent!;
  expect(answers).not.toContain("DuckDNS");
});

it("sends a person to the ports of Proxmox while its installer waits for them", () => {
  const script = readFileSync(
    resolve(import.meta.dirname, "../../../../../../../../../deploy/proxmox/proxmox-install.sh"),
    "utf8"
  );
  guide.answer("server", ["proxmox"]);
  const says = (kind: StepKind) => stepText(stepOf(kind), "get-ready", guide.stepReader);
  const [, words] = /“([^”]+)”/.exec(says("run-installer").sees)!;
  // The installer says this before it waits.
  expect(script).toContain(words);
  expect(script.indexOf("  forward_notice\n")).toBeLessThan(script.indexOf("  run_installer ||"));
  expect(says("run-installer").body.join(" ")).toContain("Go to the next step while it waits.");
  expect(says("install-server").body[0]).toContain("only if the installer did not end with “Done”");
});

it("shows the records of an own domain for Portainer, whose form does not wait for them", async () => {
  guide.answer("server", ["portainer"]);
  docsSite.set("example.org");
  await showStep("get-domain");
  expect(document.querySelector("article")!.textContent).toMatch(
    /example\.org\s+A\s+<the IP.*\*\.example\.org\s+A\s+<the IP/s
  );
  expect(stepText(stepOf("get-domain"), "get-ready", guide.stepReader).sees).toContain("records");
  docsSite.set("name.duckdns.org");
  await showStep("get-domain");
  expect(document.querySelector("article")!.textContent).toContain("update ip");
});

it("stops a person with the wrong Home Assistant at the first step", async () => {
  guide.answer("server", ["home-assistant"]);
  await showStep(installKinds()[0].kind);
  expect(text()).toMatch(/Container and Home Assistant Core cannot install apps/);
});

it.each(["name.duckdns.org", "example.com"])(
  "says at the end of Oracle Cloud how to keep the keys, with %s",
  async (host) => {
    guide.answer("server", ["oracle-cloud"]);
    docsSite.set(host);
    await showStep("install-server");
    const after = all("article details").filter((el) => el.textContent!.startsWith("Afterwards"));
    expect(after).toHaveLength(1);
    expect(after[0].textContent).toContain("instance key");
    expect(after[0].textContent).toContain(".ssh/nocturne_oci");
    expect(after[0].textContent).toContain("DATA_PROTECTION_KEY");
    expect(after[0].textContent).toContain("Nothing backs up your data");
  }
);

it.each([
  ["proxmox", "open-ports"],
  ["home-assistant", "set-options"],
] as const)("has the settings of a proxy in the step on %s", async (place, kind) => {
  guide.answer("server", [place]);
  docsSite.set("example.com");
  await showStep(kind);
  const settings = document.querySelector("article")!.textContent!;
  expect(settings).toContain("proxy_set_header X-Forwarded-Host");
  expect(settings).toContain("HostRegexp");
  expect(settings).toContain("*.share.");
});

it("offers a provider or a free server to a person who does not know the server", async () => {
  show(QuestionScreen, { id: "server" as const });
  await press("I'm not sure");
  expect(control("Continue without an answer")).toBeUndefined();
  await press("Let a provider run it");
  expect(opened()).toEqual(["hosting"]);
  await press("Make a free server");
  expect(guide.answers.server).toEqual(["oracle-cloud"]);
});

describe("a saved plan", () => {
  const saved = (done: string[]) => ({
    key: "nocturne-docs:setup-guide",
    newValue: JSON.stringify({
      answers: { glucose: ["dexcom-g7"], hosting: ["self-hosted"], server: ["portainer"] },
      open: [],
      name: "",
      done,
      mapped: true,
      savedAt: Date.now(),
    }),
  });

  it("from before the small steps keeps a finished installation finished", () => {
    guide.sync(saved(["self-hosted/get-domain", "portainer/install-server"]));
    expect(installKinds().every((step) => guide.isDone(step))).toBe(true);
    expect(new Set(guide.done).size).toBe(guide.done.length);
    guide.sync(saved(["self-hosted/get-domain"]));
    expect(installKinds().filter((step) => guide.isDone(step))).toHaveLength(1);
    // The list now comes before the domain, and what was done before stays done.
    guide.sync(saved(["self-hosted/get-domain", "portainer/check-server"]));
    expect(guide.nextStep(guide.plan.chapters[0])?.kind).toBe("prepare");
    expect(installKinds().find((step) => !guide.isDone(step))?.kind).toBe("make-keys");
  });

  it("without an answer about the server keeps the installation that it has", () => {
    const old = JSON.parse(
      saved(["self-hosted/get-domain", "install-script/install-server"]).newValue
    );
    delete old.answers.server;
    old.open = ["server"];
    guide.sync({ key: "nocturne-docs:setup-guide", newValue: JSON.stringify(old) });
    expect(guide.answers.server).toEqual(["linux"]);
    expect(guide.open).not.toContain("server");
    expect(installKinds().every((step) => guide.isDone(step))).toBe(true);
    expect(guide.find("install-script/install-server")).toBeDefined();
  });

  it.each(["linux", "oracle-cloud"])("stays finished on %s when a domain comes later", (place) => {
    guide.answer("server", [place]);
    for (const step of installKinds()) guide.finish(step);
    docsSite.set("example.com");
    expect(installKinds().every((step) => guide.isDone(step))).toBe(true);
  });

  it("opens the same step for an address from before", () => {
    guide.sync(saved([]));
    for (const id of ["self-hosted/get-domain", "portainer/install-server"]) {
      expect(guide.find(id)?.step.id).toBe(id);
    }
  });
});

describe("a command", () => {
  it("has the domain, and is copied without it in analytics", async () => {
    guide.answer("server", ["linux"]);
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
    await showStep("make-keys");
    await press("Download nocturne-keys");
    document.getElementById("env-saved")!.click();
    flushSync();
    return keys();
  }
  const field = () => all("article li").findLast((el) => el.textContent!.includes("Instance key"))!;

  it("are in the form of a later step, and follow the domain", async () => {
    const made = await makeKeys();
    expect(new Set(made).size).toBeGreaterThanOrEqual(6);
    await showStep("add-template");
    await showStep("install-server");
    const [shown] = field().textContent!.match(KEY)!;
    expect(made).toContain(shown);

    docsSite.set("other.example.com");
    await showStep("make-keys");
    expect(all("pre code")[0].textContent).toContain("BASE_DOMAIN=other.example.com");
    expect(keys()).toEqual(made);
    // The saved file has the old domain.
    await showStep("install-server");
    expect(field().textContent).not.toMatch(KEY);
  });

  it("send a person who loaded the page again to the file", async () => {
    guide.answer("server", ["portainer"]);
    docsSite.set("example.com");
    await showStep("install-server");
    expect(field().textContent).not.toMatch(KEY);
    expect(text()).toContain("If you downloaded the file before, copy each value from that file.");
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
    const found: unknown[] = [];
    const look = () => found.push(all("a").map((el) => el.getAttribute("href")));
    look();
    await press("I see this");
    await showStep("install-server");
    const copies = all("article button[aria-label^='Copy']");
    expect(copies.length).toBeGreaterThan(6);
    for (const copy of copies) copy.click();
    await vi.waitFor(() => expect(plausible.mock.calls.length).toBeGreaterThan(6));
    expect(vi.mocked(navigator.clipboard.writeText).mock.calls.flat()).toContain(made[0]);
    expect(all("[data-install-step]")).toEqual([]);
    look();
    await press("I see this");
    show(OnePage, {});
    const seen = JSON.stringify([
      found,
      { ...localStorage },
      plausible.mock.calls,
      vi.mocked(goto).mock.calls,
      document.body.innerHTML,
    ]);
    for (const key of made) expect(seen).not.toContain(key);
  });
});

describe("the field for the domain", () => {
  it("keeps what the person types while the step loads", async () => {
    guide.answer("server", ["home-assistant"]);
    show(StepScreen, { place: guide.find(stepOf("get-domain").id)!, stuck: false });
    await type("#docs-site", "nocturne.");
    await vi.waitFor(() => {
      flushSync();
      expect(all("article")).toHaveLength(1);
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

  it("lists the first screens of a new server, in the order of the app", () => {
    const app = resolve(import.meta.dirname, "../../../../../../app/src");
    const setup = resolve(app, "routes/(unauthenticated)/setup");
    const wizard = readFileSync(resolve(setup, "SetupWizard.svelte"), "utf8");
    const first = /const SETUP_STEPS = \[(.*?)\] as const/s.exec(wizard)![1];
    const labels = [...first.matchAll(/label: "([^"]+)"/g)].map(([, label]) => label);
    // The account step shows the codes after the passkey, and then goes on.
    const account = readFileSync(resolve(setup, "steps/AccountCreation.svelte"), "utf8");
    expect(account).toContain("<RecoveryCodes");
    const codes = readFileSync(resolve(app, "lib/components/auth/RecoveryCodes.svelte"), "utf8");
    const heading = /<h3[^>]*>([^<]+)<\/h3>/.exec(codes)![1];

    const { asked, sees } = stepText(stepOf("open-site"), "site", guide.stepReader);
    expect(asked?.map(({ asks }) => asks)).toEqual([...labels, heading]);
    expect(asked![0].permanent).toBe("You cannot change the slug later.");
    for (const [screen, props] of [
      [StepScreen, { place: guide.find(stepOf("open-site").id)!, stuck: false }],
      [OnePage, {}],
    ] as [Component<Record<string, unknown>>, Record<string, unknown>][]) {
      show(screen, props);
      expect(all("strong").map((el) => el.textContent)).toContain(asked![0].permanent);
    }
    expect(sees).toContain("Who is Nocturne for?");
    guide.answer("hosting", ["hosted"]);
    expect(stepText(stepOf("open-site"), "site", guide.stepReader).asked).toBeUndefined();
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

  it("ask for a second channel that wakes a person, and In-app does not", () => {
    const step: PlanStep = {
      id: "discord/add-channel-without-relay",
      kind: "add-channel-without-relay",
      product: "discord",
    };
    const { sees } = stepText(step, "alerts", { asker: { self: true, name: "" } });
    expect(sees).toMatch(/^Email, or a chat app that is not Discord/);
  });

  it("name the chat account on the step of the chat app, and not on the second channel", () => {
    const [chapter] = chapters(["discord"]).filter(({ id }) => id === "alerts");
    const at = (kind: StepKind) => {
      const index = chapter.steps.findIndex((step) => step.kind === kind);
      show(StepScreen, { place: { chapter, step: chapter.steps[index], index }, stuck: false });
      return text();
    };
    expect(at("add-channel-without-relay")).not.toContain("A Discord account");
    expect(at("link-chat-account")).toContain("A Discord account");
  });

  it("have a channel without the relay before the one that can use it", () => {
    expect(kinds(["discord"])).toEqual([
      "keep-device-alarms",
      "make-alert-rule",
      "add-channel-without-relay",
      "link-chat-account",
      "add-channel",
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
