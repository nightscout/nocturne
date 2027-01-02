import * as catalog from "osaid-compatibility-matrix";
import { describe, expect, it } from "vitest";
import { matrix, readMatrix } from "./matrix.js";
import { planFor, systemOptions, type ChapterId, type Plan, type Selections } from "./plan.js";
import { PRODUCTS } from "./products.js";

const order = (plan: Plan) => plan.chapters.map(({ id }) => id);
const chapter = (plan: Plan, id: ChapterId) => {
  const found = plan.chapters.find((c) => c.id === id);
  if (!found) throw new Error(`The plan has no ${id} chapter`);
  return found;
};
const productsOf = (plan: Plan, id: ChapterId) => [
  ...new Set(chapter(plan, id).steps.flatMap(({ product }) => product ?? [])),
];
const stepsOf = (plan: Plan, id: ChapterId) => chapter(plan, id).steps.map((step) => step.kind);

const NEW: Selections = { start: "new", hosting: "hosted" };
/** A person who has a site, with the direct steps of each connector and app. */
const SITE: Selections = { ...NEW, hasSite: true };
const NIGHTSCOUT: Selections = { start: "nightscout", hosting: "hosted" };

const LINUX = ["check-server", "get-domain", "connect-to-server", "install-server"];

describe("a person who sets it up for someone else", () => {
  const plan = planFor({ ...NEW, sensor: "dexcom-g7", handOver: true });

  it("hands the site over at the end, and leaves the alerts to the new owner", () => {
    expect(stepsOf(plan, "followers")).toEqual(["hand-over"]);
    expect(stepsOf(plan, "alerts")).toEqual(["keep-device-alarms"]);
    expect(order(plan).at(-1)).toBe("followers");
  });

  it("moves no sender away from Nightscout, because only the new owner can set up the alerts", () => {
    const moving = planFor({
      ...NIGHTSCOUT,
      sensor: "dexcom-g7",
      pump: "omnipod-5",
      system: "SmartAdjust",
      handOver: true,
    });
    for (const id of ["glucose", "insulin", "turn-off-nightscout"] as const) {
      expect(chapter(moving, id)).toMatchObject({ status: "not-yet", steps: [] });
      expect(chapter(moving, id).waitsFor).toContain("new-owner");
    }
    expect(moving.chapters.flatMap(({ steps }) => steps.map(({ kind }) => kind))).not.toContain(
      "check-alerts"
    );
  });

  it("does so after the screens and the people that they selected", () => {
    const more = planFor({ ...NEW, sensor: "dexcom-g7", handOver: true, products: ["clock"] });
    expect(stepsOf(more, "followers")).toEqual(["make-clock", "open-clock", "hand-over"]);
  });
});

describe("a person without a site", () => {
  const products = ["clock", "googlehealth", "email"] as const;

  it("gets ready, creates the site, sees the first reading, and then does the rest", () => {
    const answers = {
      sensor: "dexcom-g7",
      pump: "tslim-x2",
      system: "Control-IQ",
      products,
    } as const;
    const start = ["get-ready", "site", "first-reading"];
    const rest = ["alerts", "insulin", "more-data", "followers"];
    expect(order(planFor({ ...NEW, ...answers }))).toEqual([...start, ...rest]);
    expect(order(planFor({ ...NEW, ...answers, hosting: "self-hosted" }))).toEqual([
      ...start,
      "server",
      ...rest,
    ]);
  });

  it.each(["hosted", "self-hosted"] as const)(
    "%s with Nightscout: the same start, then alerts, followers, senders, and turning off last",
    (hosting) => {
      const plan = planFor({
        ...NIGHTSCOUT,
        hosting,
        sensor: "dexcom-g6",
        pump: "omnipod-5",
        system: "SmartAdjust",
        products: ["sugarmate", "googlehealth", "telegram"],
      });
      expect(order(plan)).toEqual([
        "get-ready",
        "site",
        "first-reading",
        ...(hosting === "self-hosted" ? ["server"] : []),
        "alerts",
        "followers",
        "glucose",
        "insulin",
        "more-data",
        "turn-off-nightscout",
      ]);
    }
  );

  it("prepares what the first source needs, outside Nocturne", () => {
    const prepared = (more: Partial<Selections>) => {
      const { steps, needs } = chapter(planFor({ ...NEW, ...more }), "get-ready");
      expect(steps.map(({ kind }) => kind)).toEqual(needs.map(() => "prepare"));
      expect(steps.map(({ need }) => need)).toEqual(needs);
      return steps.map(({ product, need }) => [product, need]);
    };
    expect(prepared({ sensor: "dexcom-g7" })).toEqual([["dexcom", "dexcom-share"]]);
    expect(prepared({ pump: "omnipod-5", system: "loop" })).toEqual([
      ["loop", "app-shows-glucose"],
    ]);
    expect(prepared({ start: "nightscout", sensor: "dexcom-g7" })).toEqual([
      ["nightscout", "nightscout-secret"],
    ]);
  });

  it("says before it starts that the source is late, and what else there is", () => {
    const answers = { sensor: "dexcom-one-plus", products: ["glooko", "tidepool"] } as const;
    const ready = chapter(planFor({ ...NEW, ...answers }), "get-ready");
    expect(ready.limits).toContain("late-data");
    expect(ready.alternatives).toEqual(["tidepool"]);
  });

  it("has nothing to prepare for a sensor without a way, except an own server", () => {
    const sensor = "dexcom-one-plus";
    const plan = planFor({ ...NEW, hosting: "hosted", sensor });
    expect(order(plan).slice(0, 2)).toEqual(["site", "first-reading"]);
    expect(chapter(plan, "first-reading")).toMatchObject({
      status: "not-yet",
      waitsFor: ["glucose"],
    });
    const own = chapter(
      planFor({ ...NEW, hosting: "self-hosted", server: "linux", sensor }),
      "get-ready"
    );
    expect(own.status).toBe("to-do");
    expect(own.steps.map(({ kind }) => kind)).toEqual(LINUX);
  });

  it("leaves the list of what a server needs to the first step of its installation", () => {
    for (const server of ["linux", "oracle-cloud"] as const) {
      const own = { ...NEW, hosting: "self-hosted", server, sensor: "libre2" } as const;
      expect(chapter(planFor(own), "get-ready").needs).toEqual(["librelinkup-follower"]);
    }
    const hosted = planFor({ ...NEW, hosting: "hosted", sensor: "libre2" });
    expect(chapter(hosted, "site").needs).toContain("provider-account");
  });

  it("prepares the sensor first, and then the domain and the server of an own site", () => {
    const own = { hosting: "self-hosted", server: "linux", sensor: "dexcom-g7" } as const;
    const server = LINUX;
    expect(stepsOf(planFor({ ...NEW, ...own }), "get-ready")).toEqual(["prepare", ...server]);
    expect(stepsOf(planFor({ ...NIGHTSCOUT, ...own }), "get-ready")).toEqual([
      "prepare",
      ...server,
    ]);
    expect(
      stepsOf(planFor({ ...NEW, hosting: "self-hosted", server: "linux" }), "get-ready")
    ).toEqual(server);
    expect(stepsOf(planFor({ ...SITE, ...own }), "glucose")).not.toContain("install-server");
  });

  it("has one step for each action of an own server, and one more for the records of a domain", () => {
    const of = (server: Selections["server"], ownDomain?: boolean) =>
      chapter(planFor({ ...NEW, hosting: "self-hosted", server, ownDomain }), "get-ready").steps;
    const kinds = (...about: Parameters<typeof of>) => of(...about).map(({ kind }) => kind);
    expect(kinds("linux", true)).toEqual([
      "check-server",
      "get-domain",
      "point-domain",
      "connect-to-server",
      "install-server",
    ]);
    const account = ["create-oracle-account", "get-domain", "keep-free", "open-cloud-shell"];
    expect(kinds("oracle-cloud")).toEqual([...account, "install-server"]);
    expect(kinds("oracle-cloud", true)).toEqual([...account, "run-installer", "install-server"]);
    // Without an answer, there is probably no server.
    expect(kinds(undefined)).toEqual(kinds("oracle-cloud"));
    expect(kinds("proxmox")).toEqual([
      "check-server",
      "get-domain",
      "run-installer",
      "open-ports",
      "install-server",
    ]);
    expect(kinds("portainer")).toEqual([
      "check-server",
      "get-domain",
      "make-keys",
      "add-template",
      "install-server",
    ]);
    expect(kinds("home-assistant")).toEqual([
      "check-server",
      "get-domain",
      "add-repository",
      "set-options",
      "open-ports",
      "install-server",
    ]);
    for (const server of ["linux", "oracle-cloud", "proxmox", "portainer"] as const) {
      const guide = server === "linux" ? "install-script" : server;
      const ids = of(server, true).map(({ id }) => id);
      expect(ids[1]).toBe("self-hosted/get-domain");
      expect(ids.at(-1)).toBe(`${guide}/install-server`);
      expect(ids.filter((id) => !id.startsWith(`${guide}/`))).toEqual([ids[1]]);
    }
  });

  it("creates the site and connects one source in the first-run setup", () => {
    const answers = {
      sensor: "dexcom-g7",
      pump: "tslim-x2",
      system: "Control-IQ",
      products: ["tidepool"],
    } as const;
    const hosted = planFor({ ...NEW, ...answers });
    expect(stepsOf(hosted, "site")).toEqual(["sign-up-provider", "open-site", "connect-in-setup"]);
    expect(productsOf(hosted, "site")).toEqual(["dexcom"]);
    expect(productsOf(hosted, "insulin")).toEqual(["tandem"]);
    expect(order(hosted)).not.toContain("glucose");

    const own = planFor({ ...NEW, ...answers, hosting: "self-hosted" });
    expect(stepsOf(own, "site")).toEqual(["open-site", "connect-in-setup"]);

    const nightscout = planFor({ ...NIGHTSCOUT, ...answers });
    expect(stepsOf(nightscout, "site").at(-1)).toBe("connect-nightscout-in-setup");
    expect(productsOf(nightscout, "site")).toEqual(["nightscout"]);
  });

  it("is asked for the sensor before there is a first source", () => {
    const plan = planFor(NEW);
    expect(chapter(plan, "get-ready")).toMatchObject({ status: "needs-answer", asks: ["sensor"] });
    expect(chapter(plan, "first-reading")).toMatchObject({
      status: "needs-answer",
      asks: ["sensor"],
      steps: [],
    });
    expect(plan.safeToStopAfter).toBeNull();
    expect(stepsOf(plan, "site")).toEqual([
      "sign-up-provider",
      "open-site",
      "skip-source-in-setup",
    ]);
  });

  it("is asked where the site runs", () => {
    const site = chapter(planFor({ start: "new" }), "site");
    expect([site.status, site.asks]).toEqual(["needs-answer", ["hosting"]]);
  });
});

describe("a person with a site", () => {
  it("keeps the direct steps of the connector or the app", () => {
    const plan = planFor({ ...SITE, sensor: "dexcom-g7" });
    expect(order(plan)).toEqual(["glucose", "first-reading", "alerts"]);
    expect(stepsOf(plan, "glucose")).toEqual([
      "add-connector",
      "enter-account",
      "turn-on-connector",
      "check-active",
    ]);
    const loop = planFor({ ...SITE, pump: "omnipod-dash", system: "loop" });
    expect(stepsOf(loop, "glucose")).toEqual([
      "create-app-token",
      "enter-site-in-app",
      "check-active",
    ]);
  });

  it("connects Nightscout directly, and then has the same order", () => {
    const plan = planFor({ ...NIGHTSCOUT, hasSite: true, sensor: "dexcom-g7", pump: "none" });
    expect(order(plan)).toEqual([
      "side-by-side",
      "first-reading",
      "alerts",
      "followers",
      "glucose",
      "turn-off-nightscout",
    ]);
    expect(stepsOf(plan, "side-by-side")).toEqual(["connect-nightscout", "import-history"]);
    expect(chapter(plan, "side-by-side").needs).toEqual(["nightscout-secret"]);
  });

  it("is asked who runs the server only when a product needs it", () => {
    const answers = { start: "new", hasSite: true, sensor: "dexcom-g7" } as const;
    expect(order(planFor(answers))).not.toContain("server");
    expect(chapter(planFor({ ...answers, products: ["email"] }), "server")).toMatchObject({
      status: "needs-answer",
      asks: ["hosting"],
    });
  });
});

it("never moves glucose to the Nightscout site itself", () => {
  const plan = planFor({ ...NIGHTSCOUT, products: ["nightscout"] });
  expect(chapter(plan, "glucose")).toMatchObject({ status: "needs-answer", asks: ["sensor"] });
});

describe("what runs the pump", () => {
  it("is asked with the pump's own automation among the answers", () => {
    const options = (pump: Parameters<typeof systemOptions>[0]) =>
      systemOptions(pump).map(({ id }) => id);
    expect(options("omnipod-5")).toEqual(["SmartAdjust", "loop", "trio", "iaps", "by-hand"]);
    expect(options("medtrum-nano")).toEqual(["TouchCare", "trio", "aaps", "iaps", "by-hand"]);
  });

  it("has iAPS only for the pumps that its project names, and Rockit for none", () => {
    const pumpsOf = (app: string) =>
      matrix.pumps.map(({ id }) => id).filter((id) => systemOptions(id).some((o) => o.id === app));
    expect(pumpsOf("iaps").sort()).toEqual([
      "dana-i",
      "dana-rs",
      "medtronic-paradigm",
      "medtrum-nano",
      "omnipod-5",
      "omnipod-dash",
      "omnipod-eros",
    ]);
    expect(pumpsOf("rockit")).toEqual([]);
  });

  it("keeps an app of an older plan, and says that no source lists it for the pump", () => {
    const own = (pump: Parameters<typeof systemOptions>[0], app: string) =>
      systemOptions(pump, matrix, [app]).find(({ id }) => id === app);
    expect(own("equil", "iaps")).toMatchObject({ withoutSource: true });
    expect(own("omnipod-dash", "rockit")).toMatchObject({ withoutSource: true });
    expect(own("omnipod-dash", "iaps")).toMatchObject({ withoutSource: false });
    expect(own("tslim-x2", "iaps")).toBeUndefined();
    const plan = planFor({ ...SITE, sensor: "dexcom-g7", pump: "equil", system: "iaps" });
    expect(productsOf(plan, "glucose")).toEqual(["iaps"]);
  });

  it("is asked before anything is covered", () => {
    const plan = planFor({ ...SITE, sensor: "dexcom-g7", pump: "omnipod-5" });
    expect(chapter(plan, "insulin")).toMatchObject({ status: "needs-answer", asks: ["system"] });
    expect(plan.covered).toEqual([]);
  });

  it("decides what is covered, and the pump does not", () => {
    const answers = { ...SITE, sensor: "dexcom-g7", pump: "omnipod-5" } as const;

    const loop = planFor({ ...answers, system: "loop" });
    expect(productsOf(loop, "glucose")).toEqual(["loop"]);
    expect(chapter(loop, "insulin")).toMatchObject({ status: "covered", coveredBy: "loop" });
    expect(loop.covered).toEqual([
      { what: "sensor", by: "loop" },
      { what: "pump", by: "loop" },
    ]);

    const own = planFor({ ...answers, system: "SmartAdjust" });
    expect(productsOf(own, "glucose")).toEqual(["dexcom"]);
    expect(chapter(own, "insulin").status).toBe("to-do");
    expect(productsOf(own, "insulin")).toEqual(["glooko"]);
    expect(chapter(own, "insulin").limits).toContain("late-data");
    expect(own.covered).toEqual([]);
  });

  it("covers the sensor when the pump's own automation brings live glucose", () => {
    const plan = planFor({
      ...SITE,
      sensor: "libre3-plus",
      pump: "twiist",
      system: "twiist Loop",
    });
    expect(productsOf(plan, "glucose")).toEqual(["twiist"]);
    expect(chapter(plan, "glucose").alternatives).toEqual(["librelinkup"]);
    expect(plan.covered).toContainEqual({ what: "sensor", by: "twiist" });
  });

  it.each([
    ["minimed-780g", "carelink"],
    ["twiist", "twiist"],
  ] as const)("does not cover a sensor that %s does not read", (pump, account) => {
    for (const { id: system, kind } of systemOptions(pump)) {
      if (kind === "open-source" || kind === "unlisted") continue;
      const plan = planFor({ ...SITE, sensor: "dexcom-g6", pump, system });
      expect(productsOf(plan, "glucose")).toEqual(["dexcom"]);
      expect(productsOf(plan, "insulin")).toEqual([account]);
      expect(plan.covered).toEqual([]);

      const products = [account, "dexcom"] as const;
      const picked = planFor({ ...SITE, sensor: "dexcom-g6", pump, system, products });
      expect(productsOf(picked, "glucose")).toEqual(["dexcom"]);
      expect(picked.covered).toEqual([]);
    }
  });

  it("offers no open-source app for a pump that none of them runs", () => {
    expect(systemOptions("tslim-x2").map(({ id }) => id)).toEqual([
      "Control-IQ",
      "Control-IQ+",
      "by-hand",
    ]);
  });

  it("is asked again when the pump of the answer changed", () => {
    const plan = planFor({ ...SITE, sensor: "dexcom-g7", pump: "tslim-x2", system: "loop" });
    expect(chapter(plan, "insulin")).toMatchObject({ status: "needs-answer", asks: ["system"] });
    expect(productsOf(plan, "glucose")).toEqual(["dexcom"]);
  });

  it("can be nothing", () => {
    const plan = planFor({ ...SITE, sensor: "dexcom-g7", pump: "tslim-x2", system: "by-hand" });
    expect(productsOf(plan, "insulin")).toEqual(["tandem"]);
  });
});

describe("the sources of a plan", () => {
  const sources = (more: Partial<Selections>) =>
    planFor({ ...SITE, sensor: "dexcom-g7", ...more }).sources;

  it("are who brings the glucose and the insulin", () => {
    expect(sources({})).toEqual({ glucose: "dexcom", insulin: undefined });
    expect(sources({ pump: "tslim-x2", system: "Control-IQ" })).toEqual({
      glucose: "dexcom",
      insulin: "tandem",
    });
    // One app brings both.
    expect(sources({ pump: "omnipod-dash", system: "loop" })).toEqual({
      glucose: "loop",
      insulin: "loop",
    });
    expect(sources({ pump: "omnipod-dash" })).toEqual({ glucose: "dexcom", insulin: undefined });
  });

  it("stay the same while the move from Nightscout waits", () => {
    const waits = { start: "nightscout", handOver: true, products: ["zukka"] } as const;
    const plan = planFor({ ...SITE, sensor: "dexcom-g7", ...waits });
    expect(chapter(plan, "glucose").status).toBe("not-yet");
    expect(plan.sources.glucose).toBe("zukka");
  });
});

describe("one live path", () => {
  it("is all there is when several selections carry glucose", () => {
    const plan = planFor({
      ...SITE,
      sensor: "dexcom-g7",
      pump: "dana-i",
      system: "aaps",
      products: ["xdrip", "dexcom", "tidepool"],
    });
    expect(productsOf(plan, "glucose")).toEqual(["aaps"]);
    expect(chapter(plan, "glucose").alternatives).toEqual(["xdrip", "dexcom", "tidepool"]);
    expect(plan.covered.map(({ what, by }) => [what, by])).toEqual([
      ["sensor", "aaps"],
      ["pump", "aaps"],
      ["xdrip", "aaps"],
      ["dexcom", "aaps"],
      ["tidepool", "aaps"],
    ]);
  });

  it("is a live way before a late one, whatever comes first", () => {
    const plan = planFor({
      ...SITE,
      sensor: "dexcom-g7",
      pump: "tslim-x2",
      system: "Control-IQ+",
    });
    expect(productsOf(plan, "glucose")).toEqual(["dexcom"]);
    expect(productsOf(plan, "insulin")).toEqual(["tandem"]);
  });

  it("is the app that reads the sensor before the account of its maker", () => {
    const plan = planFor({ ...SITE, sensor: "libre2", products: ["juggluco"] });
    expect(productsOf(plan, "glucose")).toEqual(["juggluco"]);
    expect(plan.covered).toEqual([{ what: "sensor", by: "juggluco" }]);
  });

  it("names the way that carries the insulin of an account", () => {
    const plan = planFor({ ...SITE, sensor: "dexcom-g7", products: ["glooko", "tidepool"] });
    expect(productsOf(plan, "insulin")).toEqual(["glooko"]);
    expect(plan.covered).toEqual([{ what: "tidepool", by: "glooko" }]);
  });
});

describe("a self-hosted owner", () => {
  const products = ["googlehealth", "email", "telegram", "oura", "webhook"] as const;

  it("sets up Google Health, email and chat bots before the chapters that use them", () => {
    const plan = planFor({ ...SITE, hosting: "self-hosted", sensor: "dexcom-g7", products });
    expect(productsOf(plan, "server")).toEqual(["googlehealth", "email", "telegram"]);
    expect(new Set(stepsOf(plan, "server"))).toEqual(new Set(["set-up-on-server"]));
    const at = (id: ChapterId) => order(plan).indexOf(id);
    expect(at("server")).toBeGreaterThan(at("first-reading"));
    expect(at("server")).toBeLessThan(at("more-data"));
    // Alerts do not wait for a server part that they do not need.
    const health = { ...NEW, hosting: "self-hosted", sensor: "dexcom-g7" } as const;
    expect(order(planFor({ ...health, products: ["googlehealth"] })).slice(3)).toEqual([
      "alerts",
      "server",
      "more-data",
    ]);
    expect(at("server")).toBeLessThan(at("alerts"));
  });

  it("is the only one with that chapter, and a hosted person learns who to ask", () => {
    const plan = planFor({ ...SITE, sensor: "dexcom-g7", products });
    expect(order(plan)).not.toContain("server");
    expect(chapter(plan, "more-data").needs).toContain("server-turned-on");
  });

  it("has no server chapter without a product that needs it", () => {
    const plan = planFor({ ...SITE, hosting: "self-hosted", sensor: "dexcom-g7" });
    expect(order(plan)).not.toContain("server");
  });
});

describe("mylife", () => {
  it("leads to Glooko, after its history is copied", () => {
    const plan = planFor({ ...SITE, sensor: "dexcom-g6", products: ["mylife"] });
    expect(order(plan)).toEqual(["glucose", "first-reading", "alerts", "import", "insulin"]);
    expect(stepsOf(plan, "import")).toEqual(["copy-mylife-history"]);
    expect(productsOf(plan, "insulin")).toEqual(["glooko"]);
  });

  it("copies its history before the parts that can take days", () => {
    const plan = planFor({ ...NIGHTSCOUT, products: ["mylife"] });
    expect(order(plan).slice(2, 6)).toEqual(["first-reading", "alerts", "import", "followers"]);
    expect(stepsOf(plan, "import")).toEqual(["copy-mylife-history"]);
  });

  it.each(["ypsopump", "dana-i"] as const)("is not where CamAPS FX on %s leads", (pump) => {
    const plan = planFor({ ...SITE, sensor: "dexcom-g6", pump, system: "CamAPS FX" });
    expect(productsOf(plan, "insulin")).toEqual(["glooko"]);
  });
});

describe("a product with no way", () => {
  it("says not yet for a pump", () => {
    const plan = planFor({
      ...SITE,
      sensor: "dexcom-g7",
      pump: "medtrum-nano",
      system: "TouchCare",
    });
    expect(chapter(plan, "insulin")).toMatchObject({ status: "not-yet", steps: [] });
    expect(plan.safeToStopAfter).toBe("first-reading");
  });

  it("says not yet for a sensor, and then never that it is safe to stop", () => {
    const plan = planFor({ ...SITE, sensor: "dexcom-one-plus" });
    expect(chapter(plan, "glucose").status).toBe("not-yet");
    expect(plan.safeToStopAfter).toBeNull();
    expect(plan.chapters.every(({ optional }) => !optional)).toBe(true);
  });

  it("names it beside the ones that work", () => {
    const plan = planFor({ ...SITE, sensor: "dexcom-g7", products: ["pebble", "clock", "sms"] });
    expect(chapter(plan, "followers")).toMatchObject({ status: "to-do", notYet: ["pebble"] });
    expect(productsOf(plan, "followers")).toEqual(["clock"]);
    expect(chapter(plan, "alerts").notYet).toEqual(["sms"]);
    expect(chapter(planFor({ ...SITE, products: ["pebble"] }), "followers").status).toBe("not-yet");
  });
});

describe("late glucose", () => {
  const camaps = { ...SITE, pump: "ypsopump", system: "CamAPS FX" } as const;

  it("asks for the sensor, which can have a live way", () => {
    expect(chapter(planFor(camaps), "glucose")).toMatchObject({
      status: "needs-answer",
      asks: ["sensor"],
      alternatives: ["glooko"],
    });
  });

  it("does not cover the insulin while the chapter only asks", () => {
    const insulin = chapter(planFor(camaps), "insulin");
    expect(insulin).toMatchObject({ status: "to-do" });
    expect(productsOf(planFor(camaps), "insulin")).toEqual(["glooko"]);
  });

  it("is used when the sensor has no live way, with its limit and the setting it needs", () => {
    const plan = planFor({ ...camaps, sensor: "dexcom-one-plus", products: ["glooko"] });
    expect(productsOf(plan, "glucose")).toEqual(["glooko"]);
    expect(chapter(plan, "glucose").limits).toContain("late-data");
    expect(stepsOf(plan, "first-reading")).toContain("turn-on-cgm-backfill");
    expect(plan.covered).not.toContainEqual({ what: "sensor", by: "glooko" });
  });
});

describe("when to stop", () => {
  it("is safe after the first reading, and everything after that is optional", () => {
    for (const start of ["new", "nightscout"] as const) {
      for (const hasSite of [false, true]) {
        const plan = planFor({ ...NEW, start, hasSite, sensor: "dexcom-g7", products: ["clock"] });
        expect(plan.safeToStopAfter).toBe("first-reading");
        expect(stepsOf(plan, "first-reading")).toEqual(["check-glucose"]);
        const stop = order(plan).indexOf("first-reading");
        expect(plan.chapters.map(({ optional }) => optional)).toEqual(
          order(plan).map((_, index) => index > stop)
        );
      }
    }
  });

  it("says at the first reading when it is late", () => {
    const plan = planFor({ ...NEW, sensor: "dexcom-one-plus", products: ["glooko"] });
    expect(chapter(plan, "first-reading").limits).toContain("late-data");
    expect(stepsOf(plan, "first-reading")).toEqual(["turn-on-cgm-backfill", "check-glucose"]);
  });
});

const MOVED = { sensor: "dexcom-g7", pump: "omnipod-5", system: "SmartAdjust" } as const;

describe("moving the senders", () => {
  it("asks for the pump, whose insulin can come from Nightscout today", () => {
    const plan = planFor({ ...NIGHTSCOUT, sensor: "dexcom-g7" });
    expect(chapter(plan, "insulin")).toMatchObject({ status: "needs-answer", asks: ["pump"] });
  });

  it("first checks that nobody uses Nightscout, one time", () => {
    const plan = planFor({ ...NIGHTSCOUT, ...MOVED });
    expect(stepsOf(plan, "glucose")).toEqual([
      "check-nobody-uses-nightscout",
      "check-alerts",
      "add-connector",
      "enter-account",
      "turn-on-connector",
      "check-active",
    ]);
    expect(productsOf(plan, "insulin")).toEqual(["glooko"]);
    expect(stepsOf(plan, "insulin")).not.toContain("check-nobody-uses-nightscout");
    const checks = plan.chapters.flatMap(({ steps }) =>
      steps.filter(({ kind }) => kind === "check-alerts").map(({ id }) => id)
    );
    expect(new Set(checks).size).toBe(2);
    // Glucose has no way of its own here, so the insulin is the first to move.
    const insulin = planFor({ ...NIGHTSCOUT, ...MOVED, sensor: "dexcom-one-plus" });
    expect(stepsOf(insulin, "insulin")[0]).toBe("check-nobody-uses-nightscout");
  });

  it.each([
    ["pebble", "followers"],
    ["sms", "alerts"],
  ] as const)("waits while %s keeps the person on Nightscout", (id, waitsFor) => {
    const plan = planFor({ ...NIGHTSCOUT, ...MOVED, products: [id] });
    for (const sender of ["glucose", "insulin"] as const) {
      expect(chapter(plan, sender)).toMatchObject({
        status: "not-yet",
        waitsFor: [waitsFor],
        steps: [],
      });
    }
    // A person without Nightscout has nobody to leave behind.
    expect(chapter(planFor({ ...SITE, ...MOVED, products: [id] }), "glucose").status).toBe("to-do");
  });

  it("puts the setting for the glucose of Glooko beside its connector", () => {
    const plan = planFor({ ...NIGHTSCOUT, sensor: "dexcom-one-plus", products: ["glooko"] });
    expect(stepsOf(plan, "glucose")).toContain("turn-on-cgm-backfill");
    expect(stepsOf(plan, "first-reading")).toEqual(["check-glucose"]);
  });
});

describe("turning Nightscout off", () => {
  const off = (more: Partial<Selections>) => {
    const plan = planFor({ ...NIGHTSCOUT, ...more });
    expect(order(plan).at(-1)).toBe("turn-off-nightscout");
    return chapter(plan, "turn-off-nightscout");
  };

  it("is optional, and possible when everything has moved", () => {
    const last = off(MOVED);
    expect(last).toMatchObject({ status: "to-do", optional: true, waitsFor: [], asks: [] });
    expect(last.steps.map(({ kind }) => kind)).toEqual([
      "check-every-app",
      "check-alerts",
      "compare-days",
      "turn-off-nightscout-connector",
      "export-nightscout",
      "stop-nightscout",
    ]);
    expect(off({ sensor: "dexcom-g7", pump: "none" }).status).toBe("to-do");
  });

  it.each([
    ["the pump", { sensor: "dexcom-g7" }, ["pump"]],
    ["the pump, with an app that sends insulin", { products: ["loop"] }, ["pump"]],
    ["what runs the pump", { sensor: "dexcom-g7", pump: "omnipod-5" }, ["system"]],
    [
      "what runs the pump, for an answer that the pump does not offer",
      { sensor: "dexcom-g7", pump: "tslim-x2", system: "loop" },
      ["system"],
    ],
    ["the sensor", { pump: "none" }, ["sensor"]],
    ["the sensor and the pump", {}, ["sensor", "pump"]],
  ] as [string, Partial<Selections>, string[]][])("asks for %s first", (_what, more, asks) => {
    expect(off(more)).toMatchObject({ status: "needs-answer", asks, steps: [], optional: true });
  });

  it.each([
    ["the sensor has no way", { sensor: "dexcom-one-plus", pump: "none" }, ["glucose"]],
    [
      "glucose would become late",
      { sensor: "dexcom-one-plus", pump: "none", products: ["glooko"] },
      ["late-glucose"],
    ],
    [
      "the pump has no way",
      { sensor: "dexcom-g7", pump: "medtrum-nano", system: "TouchCare" },
      ["insulin"],
    ],
    ["an alert channel has no way", { ...MOVED, products: ["sms"] }, ["alerts"]],
    ["a follower has no way", { ...MOVED, products: ["pebble"] }, ["followers"]],
  ] as [string, Partial<Selections>, string[]][])("waits when %s", (_why, more, waitsFor) => {
    expect(off(more)).toMatchObject({ status: "not-yet", optional: true, waitsFor, steps: [] });
  });

  it("is not in the plan of a new user", () => {
    expect(order(planFor({ ...NEW, sensor: "dexcom-g7" }))).not.toContain("turn-off-nightscout");
  });
});

describe("the id of a step", () => {
  const ids = (selections: Selections) =>
    planFor(selections).chapters.flatMap(({ steps }) => steps.map(({ id }) => id));
  const everyPlan = (["new", "nightscout"] as const).flatMap((start) =>
    [false, true].flatMap((hasSite) =>
      (["hosted", "self-hosted"] as const).flatMap((hosting) =>
        [
          ...PRODUCTS.map(({ id }) => ({ sensor: "dexcom-g7" as const, products: [id] })),
          ...catalog.sensors.map(({ id: sensor }) => ({ sensor })),
          ...catalog.pumps.flatMap(({ id: pump }) =>
            systemOptions(pump).map(({ id: system }) => ({
              sensor: "dexcom-g7" as const,
              pump,
              system,
              products: ["clock", "email"] as const,
            }))
          ),
        ].map((more): Selections => ({ start, hasSite, hosting, ...more }))
      )
    )
  );

  it("contains its product, and two products never share one", () => {
    const owners = new Map<string, string>();
    for (const selections of everyPlan) {
      for (const { id, product } of planFor(selections).chapters.flatMap(({ steps }) => steps)) {
        if (!product) continue;
        expect(id.split("/")[0].split("+")).toContain(product);
        expect(owners.get(id) ?? product).toBe(product);
        owners.set(id, product);
      }
    }
    expect(new Set(owners.values()).size).toBeGreaterThan(30);
  });

  it("never belongs to write-back, which stays off", () => {
    const kinds = new Set(
      everyPlan.flatMap((selections) =>
        planFor(selections).chapters.flatMap(({ steps }) => steps.map(({ kind }) => `${kind}`))
      )
    );
    expect(kinds.size).toBeGreaterThan(25);
    // The "Safe to disconnect" card of the app asks for write-back.
    expect([...kinds].filter((kind) => /write-?back|safe-to-disconnect/.test(kind))).toEqual([]);
  });

  it("is there one time in a plan", () => {
    for (const selections of everyPlan) {
      const all = ids(selections);
      expect(new Set(all).size).toBe(all.length);
    }
  });

  const shared = (before: Selections, after: Selections) => {
    const done = new Set(ids(before));
    return planFor(after)
      .chapters.flatMap(({ steps }) => steps)
      .filter(({ id }) => done.has(id));
  };

  it("does not carry over to the new product of a changed answer", () => {
    for (const base of [NEW, SITE]) {
      const kept = shared({ ...base, sensor: "dexcom-g7" }, { ...base, sensor: "libre3-plus" });
      expect(kept.every(({ product }) => product === undefined)).toBe(true);
      expect(kept.map(({ kind }) => kind)).not.toContain("check-glucose");
    }
  });

  it("is the same again when the person changes back", () => {
    const before = { ...NIGHTSCOUT, ...MOVED, products: ["clock"] } as const;
    const first = ids(before);
    ids({ ...before, sensor: "libre3-plus", system: "loop" });
    expect(ids(before)).toEqual(first);
    expect(ids({ ...before, products: ["email", "clock"] })).toEqual(
      expect.arrayContaining(["clock/make-clock", "dexcom/add-connector"])
    );
  });

  it("does not carry a check over to another device on the same account", () => {
    const kinds = (before: Selections, after: Selections) =>
      shared(before, after).map(({ kind }) => kind);
    const sensors = kinds({ ...NEW, sensor: "dexcom-g6" }, { ...NEW, sensor: "dexcom-g7" });
    expect(sensors).toContain("connect-in-setup");
    expect(sensors).not.toContain("prepare");
    expect(sensors).not.toContain("check-glucose");

    const moved = { ...NIGHTSCOUT, sensor: "dexcom-g7", system: "by-hand" } as const;
    const pumps = kinds({ ...moved, pump: "omnipod-5" }, { ...moved, pump: "omnipod-dash" });
    expect(pumps).toContain("stop-nightscout");
    expect(pumps).not.toContain("check-every-app");
  });

  it("does not carry a check over to a new follower, alert channel or host", () => {
    const kinds = (before: Partial<Selections>, after: Partial<Selections>) =>
      shared({ ...NIGHTSCOUT, ...MOVED, ...before }, { ...NIGHTSCOUT, ...MOVED, ...after }).map(
        ({ kind }) => kind
      );
    const followers = kinds({ products: ["clock"] }, { products: ["sugarmate"] });
    expect(followers).not.toContain("check-nobody-uses-nightscout");
    expect(followers).not.toContain("check-every-app");
    const alerts = kinds({ products: ["telegram"] }, { products: ["slack"] });
    expect(alerts).not.toContain("link-chat-account");
    expect(alerts).not.toContain("add-channel");
    const senders = kinds({ system: "SmartAdjust" }, { system: "loop" });
    expect(senders).toContain("stop-nightscout");
    expect(senders).not.toContain("check-every-app");
    expect(kinds({}, { hosting: "self-hosted" })).not.toContain("open-site");
  });
});

describe("alerts in chat apps", () => {
  const APPS = ["telegram", "slack", "discord", "whatsapp"] as const;
  const idsOf = (selections: Selections) =>
    planFor(selections).chapters.flatMap(({ steps }) => steps.map(({ id }) => id));
  const plans = [NEW, SITE, NIGHTSCOUT].flatMap((base) =>
    (["hosted", "self-hosted"] as const).map((hosting) => ({ ...base, ...MOVED, hosting }))
  );

  it("keep each step of the plan without them, and of the plan with fewer of them", () => {
    for (const plan of plans) {
      APPS.forEach((_, count) => {
        const before = idsOf({ ...plan, products: APPS.slice(0, count) });
        const after = idsOf({ ...plan, products: APPS.slice(0, count + 1) });
        expect(after).toEqual(expect.arrayContaining(before));
        expect(after.length).toBeGreaterThan(before.length);
      });
    }
  });

  it("keep each part short, also with all of them", () => {
    for (const plan of plans) {
      for (const products of [APPS, [...APPS].reverse()]) {
        for (const { id, steps } of planFor({ ...plan, products }).chapters) {
          if (["server", "alerts", "more-alerts"].includes(id)) {
            expect(steps.length, id).toBeLessThan(10);
          }
        }
      }
    }
  });

  it("put the first one into the part about alerts, and leave that part alone after it", () => {
    const [one, two] = [APPS.slice(0, 1), ["telegram", "discord"] as const].map((products) =>
      planFor({ ...NEW, hosting: "self-hosted", products })
    );
    expect(productsOf(one, "alerts")).toEqual(["telegram"]);
    expect(order(one)).not.toContain("more-alerts");
    expect(chapter(two, "alerts").steps).toEqual(chapter(one, "alerts").steps);
    expect(stepsOf(two, "more-alerts")).toEqual([
      "add-channel-without-relay",
      "link-chat-account",
      "add-channel",
    ]);
  });

  it("add a part for the server only on a server of one's own, after the first reading", () => {
    const G7 = { ...NEW, sensor: "dexcom-g7", products: ["telegram"] } as const;
    expect(order(planFor({ ...G7, hosting: "hosted" }))).not.toContain("server");
    const own = planFor({ ...G7, hosting: "self-hosted" });
    expect(own.safeToStopAfter).toBe("first-reading");
    expect(chapter(own, "server").optional).toBe(true);
    expect(order(own).indexOf("server")).toBe(order(own).indexOf("alerts") - 1);
  });
});

describe("device alarms", () => {
  it("stay on in every plan", () => {
    const starts: Selections[] = [{ start: "new" }, { start: "nightscout" }, NEW, SITE, NIGHTSCOUT];
    for (const selections of starts) {
      const plan = planFor(selections);
      expect(plan.reminders).toEqual(["keep-device-alarms"]);
      expect(stepsOf(plan, "alerts")).toEqual(["keep-device-alarms", "make-alert-rule"]);
    }
  });
});

describe("the matrix with its later fields", () => {
  const later = readMatrix({
    pumps: catalog.pumps.map((pump) =>
      pump.id === "omnipod-5"
        ? { ...pump, cloudAccounts: [{ account: "glooko", via: "Omnipod 5 Controller" }] }
        : pump
    ),
    sensors: catalog.sensors,
    algorithms: catalog.algorithms,
    cloudAccounts: [{ id: "glooko", name: "Glooko" }],
    apps: ["nightguard", "sugarmate", "xdrip", "xdrip4ios"].map((id) => ({
      id,
      name: id,
      roles: ["display"],
      platforms: [],
      reads: ["nightscout"],
    })),
  });

  it("does not carry a check over to another follower app", () => {
    const idsWith = (app: string) =>
      planFor({ ...NIGHTSCOUT, ...MOVED, followerApps: [app] }, later).chapters.flatMap((c) =>
        c.steps.map(({ id }) => id)
      );
    const kept = idsWith("nightguard").filter((id) => idsWith("xdrip").includes(id));
    expect(kept).toContain("nightscout/stop-nightscout");
    expect(kept.filter((id) => /check-(every-app|nobody)/.test(id))).toEqual([]);
  });

  it("names the account that the pump sends to", () => {
    const plan = planFor({ ...SITE, pump: "omnipod-5", system: "SmartAdjust" }, later);
    expect(chapter(plan, "insulin").pumpAccounts.map(({ via }) => via)).toEqual([
      "Omnipod 5 Controller",
    ]);
  });

  it("adds a follower app that only the matrix lists", () => {
    const followerApps = ["nightguard", "sugarmate", "xdrip", "unknown"];
    const steps = chapter(planFor({ ...SITE, followerApps }, later), "followers").steps;
    expect(steps.map(({ kind, followerApp }) => [kind, followerApp])).toEqual([
      ["create-read-token", "nightguard"],
      ["enter-site-in-app", "nightguard"],
      ["create-read-token", "xdrip"],
      ["enter-site-in-app", "xdrip"],
    ]);
    expect(order(planFor({ ...SITE, followerApps }))).not.toContain("followers");

    // xDrip4iOS can follow and send, with a token for each.
    const both = { ...SITE, products: ["xdrip4ios"], followerApps: ["xdrip4ios"] } as const;
    const ids = planFor(both, later).chapters.flatMap((c) => c.steps.map(({ id }) => id));
    expect(ids).toContain("xdrip4ios/enter-site-in-app");
    expect(ids).toContain("app.xdrip4ios/enter-site-in-app");
  });
});

describe("every combination of a pump, its systems and a sensor", () => {
  it("gives glucose at most one way, and never one that is not there", () => {
    const ways = new Set(PRODUCTS.map(({ id }) => id));
    for (const { id: pump } of catalog.pumps) {
      for (const { id: system } of systemOptions(pump)) {
        for (const { id: sensor } of catalog.sensors) {
          const answers = { hosting: "hosted", sensor, pump, system } as const;
          const direct = planFor({ start: "new", hasSite: true, ...answers });
          const moved = planFor({ start: "nightscout", ...answers });
          const setUp = planFor({ start: "new", ...answers });
          const used = productsOf(direct, "glucose");
          expect(used.length).toBeLessThanOrEqual(1);
          expect(used.every((id) => ways.has(id))).toBe(true);
          expect(productsOf(setUp, "first-reading")).toEqual(used);
          expect(productsOf(setUp, "site")).toEqual(used);
          expect(productsOf(moved, "glucose").filter((id) => id !== "nightscout")).toEqual(used);
          for (const plan of [direct, setUp, moved]) {
            const { status, coveredBy } = chapter(plan, "insulin");
            if (status === "covered") expect(used).toEqual([coveredBy]);
          }
        }
      }
    }
  });
});
