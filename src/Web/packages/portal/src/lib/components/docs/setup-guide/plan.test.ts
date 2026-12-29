import * as catalog from "osaid-compatibility-matrix";
import { describe, expect, it } from "vitest";
import { readMatrix } from "./matrix.js";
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
const stepsOf = (plan: Plan, id: ChapterId) => chapter(plan, id).steps.map((step) => step.id);

const NEW: Selections = { start: "new", hosting: "hosted" };
const NIGHTSCOUT: Selections = { start: "nightscout", hosting: "hosted" };

describe("the four routes", () => {
  it("new and hosted: the site, glucose, then the rest", () => {
    const plan = planFor({ ...NEW, sensor: "dexcom-g7", products: ["clock", "email"] });
    expect(order(plan)).toEqual(["site", "glucose", "followers", "alerts"]);
    expect(stepsOf(plan, "site")).toEqual(["sign-up-provider", "open-site"]);
    expect(productsOf(plan, "glucose")).toEqual(["dexcom"]);
  });

  it("new and self-hosted: installs, and never signs up with a provider", () => {
    const plan = planFor({ ...NEW, hosting: "self-hosted", sensor: "dexcom-g7" });
    expect(stepsOf(plan, "site")).toEqual(["install-server", "open-site"]);
  });

  it("Nightscout: side by side first, followers before senders, turning off last", () => {
    const plan = planFor({
      ...NIGHTSCOUT,
      hosting: "self-hosted",
      sensor: "dexcom-g6",
      pump: "omnipod-dash",
      system: "loop",
      products: ["sugarmate", "googlehealth"],
    });
    expect(order(plan)).toEqual([
      "site",
      "import",
      "side-by-side",
      "followers",
      "server",
      "alerts",
      "glucose",
      "insulin",
      "more-data",
      "turn-off-nightscout",
    ]);
  });

  it("Nightscout: the site is never the way that glucose moves to", () => {
    const plan = planFor({ ...NIGHTSCOUT, products: ["nightscout"] });
    expect(chapter(plan, "glucose")).toMatchObject({ status: "needs-answer", ask: "sensor" });
  });

  it("asks where the site runs when that is not known", () => {
    const site = chapter(planFor({ start: "new" }), "site");
    expect([site.status, site.ask]).toEqual(["needs-answer", "hosting"]);
  });
});

describe("what runs the pump", () => {
  it("is asked with the pump's own automation among the answers", () => {
    const options = (pump: Parameters<typeof systemOptions>[0]) =>
      systemOptions(pump).map(({ id }) => id);
    expect(options("omnipod-5")).toEqual([
      "SmartAdjust",
      "loop",
      "trio",
      "iaps",
      "rockit",
      "by-hand",
    ]);
    expect(options("medtrum-nano")).toEqual([
      "TouchCare",
      "trio",
      "aaps",
      "iaps",
      "rockit",
      "by-hand",
    ]);
  });

  it("is asked before anything is covered", () => {
    const plan = planFor({ ...NEW, sensor: "dexcom-g7", pump: "omnipod-5" });
    expect(chapter(plan, "insulin")).toMatchObject({ status: "needs-answer", ask: "system" });
    expect(plan.covered).toEqual([]);
  });

  it("decides what is covered, and the pump does not", () => {
    const answers = { ...NEW, sensor: "dexcom-g7", pump: "omnipod-5" } as const;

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
      ...NEW,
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
      const plan = planFor({ ...NEW, sensor: "dexcom-g6", pump, system });
      expect(productsOf(plan, "glucose")).toEqual(["dexcom"]);
      expect(productsOf(plan, "insulin")).toEqual([account]);
      expect(plan.covered).toEqual([]);

      const products = [account, "dexcom"] as const;
      const picked = planFor({ ...NEW, sensor: "dexcom-g6", pump, system, products });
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
    const plan = planFor({ ...NEW, sensor: "dexcom-g7", pump: "tslim-x2", system: "loop" });
    expect(chapter(plan, "insulin")).toMatchObject({ status: "needs-answer", ask: "system" });
    expect(productsOf(plan, "glucose")).toEqual(["dexcom"]);
  });

  it("can be nothing", () => {
    const plan = planFor({ ...NEW, sensor: "dexcom-g7", pump: "tslim-x2", system: "by-hand" });
    expect(productsOf(plan, "insulin")).toEqual(["tandem"]);
  });
});

describe("one live path", () => {
  it("is all there is when several selections carry glucose", () => {
    const plan = planFor({
      ...NEW,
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
      ...NEW,
      sensor: "dexcom-g7",
      pump: "tslim-x2",
      system: "Control-IQ+",
    });
    expect(productsOf(plan, "glucose")).toEqual(["dexcom"]);
    expect(productsOf(plan, "insulin")).toEqual(["tandem"]);
  });

  it("is the app that reads the sensor before the account of its maker", () => {
    const plan = planFor({ ...NEW, sensor: "libre2", products: ["juggluco"] });
    expect(productsOf(plan, "glucose")).toEqual(["juggluco"]);
    expect(plan.covered).toEqual([{ what: "sensor", by: "juggluco" }]);
  });

  it("names the way that carries the insulin of an account", () => {
    const plan = planFor({ ...NEW, sensor: "dexcom-g7", products: ["glooko", "tidepool"] });
    expect(productsOf(plan, "insulin")).toEqual(["glooko"]);
    expect(plan.covered).toEqual([{ what: "tidepool", by: "glooko" }]);
  });
});

describe("a self-hosted owner", () => {
  const products = ["googlehealth", "email", "telegram", "oura", "webhook"] as const;

  it("sets up Google Health, email and chat bots before the chapters that use them", () => {
    const plan = planFor({ ...NEW, hosting: "self-hosted", sensor: "dexcom-g7", products });
    expect(productsOf(plan, "server")).toEqual(["googlehealth", "email", "telegram"]);
    expect(new Set(stepsOf(plan, "server"))).toEqual(new Set(["set-up-on-server"]));
    const at = (id: ChapterId) => order(plan).indexOf(id);
    expect(at("server")).toBeGreaterThan(at("glucose"));
    expect(at("server")).toBeLessThan(at("more-data"));
    expect(at("server")).toBeLessThan(at("alerts"));
  });

  it("is the only one with that chapter, and a hosted person learns who to ask", () => {
    const plan = planFor({ ...NEW, sensor: "dexcom-g7", products });
    expect(order(plan)).not.toContain("server");
    expect(chapter(plan, "more-data").needs).toContain("server-turned-on");
  });

  it("has no server chapter without a product that needs it", () => {
    const plan = planFor({ ...NEW, hosting: "self-hosted", sensor: "dexcom-g7" });
    expect(order(plan)).not.toContain("server");
  });
});

describe("mylife", () => {
  it("leads to Glooko, after its history is copied", () => {
    const plan = planFor({ ...NEW, sensor: "dexcom-g6", products: ["mylife"] });
    expect(order(plan)).toEqual(["site", "import", "glucose", "insulin", "alerts"]);
    expect(stepsOf(plan, "import")).toEqual(["copy-mylife-history"]);
    expect(productsOf(plan, "insulin")).toEqual(["glooko"]);
  });

  it("adds its history to the import of a Nightscout user", () => {
    const plan = planFor({ ...NIGHTSCOUT, products: ["mylife"] });
    expect(stepsOf(plan, "import")).toEqual([
      "copy-mylife-history",
      "import-history",
      "compare-days",
    ]);
  });

  it.each(["ypsopump", "dana-i"] as const)("is not where CamAPS FX on %s leads", (pump) => {
    const plan = planFor({ ...NEW, sensor: "dexcom-g6", pump, system: "CamAPS FX" });
    expect(productsOf(plan, "insulin")).toEqual(["glooko"]);
  });
});

describe("a product with no way", () => {
  it("says not yet for a pump", () => {
    const plan = planFor({
      ...NEW,
      sensor: "dexcom-g7",
      pump: "medtrum-nano",
      system: "TouchCare",
    });
    expect(chapter(plan, "insulin")).toMatchObject({ status: "not-yet", steps: [] });
    expect(plan.safeToStopAfter).toBe("glucose");
  });

  it("says not yet for a sensor, and then never that it is safe to stop", () => {
    const plan = planFor({ ...NEW, sensor: "dexcom-one-plus" });
    expect(chapter(plan, "glucose").status).toBe("not-yet");
    expect(plan.safeToStopAfter).toBeNull();
    expect(plan.chapters.every(({ optional }) => !optional)).toBe(true);
  });

  it("names it beside the ones that work", () => {
    const plan = planFor({ ...NEW, sensor: "dexcom-g7", products: ["pebble", "clock", "sms"] });
    expect(chapter(plan, "followers")).toMatchObject({ status: "to-do", notYet: ["pebble"] });
    expect(productsOf(plan, "followers")).toEqual(["clock"]);
    expect(chapter(plan, "alerts").notYet).toEqual(["sms"]);
    expect(chapter(planFor({ ...NEW, products: ["pebble"] }), "followers").status).toBe("not-yet");
  });
});

describe("late glucose", () => {
  const camaps = { ...NEW, pump: "ypsopump", system: "CamAPS FX" } as const;

  it("asks for the sensor, which can have a live way", () => {
    expect(chapter(planFor(camaps), "glucose")).toMatchObject({
      status: "needs-answer",
      ask: "sensor",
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
    expect(stepsOf(plan, "glucose")).toContain("turn-on-cgm-backfill");
    expect(plan.covered).not.toContainEqual({ what: "sensor", by: "glooko" });
  });
});

describe("when to stop", () => {
  it("is safe once glucose shows, and everything after that is optional", () => {
    const plan = planFor({ ...NEW, sensor: "dexcom-g7", products: ["clock"] });
    expect(plan.safeToStopAfter).toBe("glucose");
    expect(stepsOf(plan, "glucose").at(-1)).toBe("check-glucose");
    expect(plan.chapters.map(({ optional }) => optional)).toEqual([false, false, true, true]);
  });

  it("is safe for a Nightscout user while both sites run", () => {
    const plan = planFor({ ...NIGHTSCOUT, sensor: "dexcom-g7" });
    expect(plan.safeToStopAfter).toBe("side-by-side");
    expect(stepsOf(plan, "side-by-side")).toEqual([
      "connect-nightscout",
      "turn-on-write-back",
      "check-glucose",
    ]);
    expect(chapter(plan, "side-by-side").needs).toEqual(["nightscout-secret"]);
    expect(plan.chapters.filter(({ optional }) => !optional).map(({ id }) => id)).toEqual([
      "site",
      "import",
      "side-by-side",
    ]);
  });
});

describe("turning Nightscout off", () => {
  const off = (more: Partial<Selections>) =>
    chapter(planFor({ ...NIGHTSCOUT, ...more }), "turn-off-nightscout");

  it("is optional, and possible when everything has moved", () => {
    const last = off({ sensor: "dexcom-g7", pump: "omnipod-5", system: "loop" });
    expect(last).toMatchObject({ status: "to-do", optional: true, waitsFor: [] });
    expect(last.steps.map(({ id }) => id)).toEqual([
      "check-every-app",
      "check-alerts",
      "check-safe-to-disconnect",
      "turn-off-nightscout-connector",
      "export-nightscout",
      "stop-nightscout",
    ]);
  });

  it.each([
    ["the sensor is not known", {}, ["glucose"]],
    ["the sensor has no way", { sensor: "dexcom-one-plus" }, ["glucose"]],
    [
      "glucose would become late",
      { sensor: "dexcom-one-plus", products: ["glooko"] },
      ["late-glucose"],
    ],
    ["the system is not known", { sensor: "dexcom-g7", pump: "omnipod-5" }, ["insulin"]],
    [
      "the pump has no way",
      { sensor: "dexcom-g7", pump: "medtrum-nano", system: "TouchCare" },
      ["insulin"],
    ],
    ["an alert channel has no way", { sensor: "dexcom-g7", products: ["sms"] }, ["alerts"]],
    ["a follower has no way", { sensor: "dexcom-g7", products: ["pebble"] }, ["followers"]],
  ] as [string, Partial<Selections>, string[]][])("waits when %s", (_why, more, waitsFor) => {
    expect(off(more)).toMatchObject({ status: "not-yet", optional: true, waitsFor, steps: [] });
  });

  it("is not in the plan of a new user", () => {
    expect(order(planFor({ ...NEW, sensor: "dexcom-g7" }))).not.toContain("turn-off-nightscout");
  });
});

describe("device alarms", () => {
  it("stay on in every plan", () => {
    const starts: Selections[] = [{ start: "new" }, { start: "nightscout" }, NEW, NIGHTSCOUT];
    for (const selections of starts) {
      const plan = planFor(selections);
      expect(plan.reminders).toEqual(["keep-device-alarms"]);
      expect(stepsOf(plan, "alerts")).toEqual([
        "keep-device-alarms",
        "make-alert-rule",
        "test-rule",
      ]);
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
    sensors: catalog.sensors.map((sensor) =>
      sensor.id === "dexcom-one-plus"
        ? { ...sensor, apps: ["dexcom-one-plus-app", "xdrip4ios", "xdrip"].map((app) => ({ app })) }
        : sensor
    ),
    algorithms: catalog.algorithms,
    cloudAccounts: [{ id: "glooko", name: "Glooko" }],
    apps: ["sugarpixel", "sugarmate", "xdrip"].map((id) => ({
      id,
      name: id,
      roles: ["display"],
      platforms: [],
      reads: ["nightscout"],
    })),
  });

  it("offers the apps that read a sensor whose maker's account Nocturne cannot read", () => {
    const plan = planFor({ ...NEW, sensor: "dexcom-one-plus" }, later);
    expect(chapter(plan, "glucose")).toMatchObject({
      status: "needs-answer",
      ask: "sensor-app",
      alternatives: ["xdrip", "xdrip4ios"],
    });
    const answered = planFor({ ...NEW, sensor: "dexcom-one-plus", products: ["xdrip"] }, later);
    expect(productsOf(answered, "glucose")).toEqual(["xdrip"]);
  });

  it("names the account that the pump sends to", () => {
    const plan = planFor({ ...NEW, pump: "omnipod-5", system: "SmartAdjust" }, later);
    expect(chapter(plan, "insulin").pumpAccounts.map(({ via }) => via)).toEqual([
      "Omnipod 5 Controller",
    ]);
  });

  it("adds a follower app that only the matrix lists", () => {
    const followerApps = ["sugarpixel", "sugarmate", "xdrip", "unknown"];
    const steps = chapter(planFor({ ...NEW, followerApps }, later), "followers").steps;
    expect(steps.map(({ id, followerApp }) => [id, followerApp])).toEqual([
      ["create-read-token", "sugarpixel"],
      ["enter-site-in-app", "sugarpixel"],
      ["create-read-token", "xdrip"],
      ["enter-site-in-app", "xdrip"],
    ]);
    expect(order(planFor({ ...NEW, followerApps }))).not.toContain("followers");
  });
});

describe("every combination of a pump, its systems and a sensor", () => {
  it("gives glucose at most one way, and never one that is not there", () => {
    const ways = new Set(PRODUCTS.map(({ id }) => id));
    for (const start of ["new", "nightscout"] as const) {
      for (const { id: pump } of catalog.pumps) {
        for (const { id: system } of systemOptions(pump)) {
          for (const { id: sensor } of catalog.sensors) {
            const plan = planFor({ start, hosting: "hosted", sensor, pump, system });
            const used = productsOf(plan, "glucose");
            expect(used.length).toBeLessThanOrEqual(1);
            expect(used.every((id) => ways.has(id))).toBe(true);
            expect(chapter(plan, "glucose").status === "to-do").toBe(used.length === 1);
            const { status, coveredBy } = chapter(plan, "insulin");
            if (status === "covered") expect(used).toEqual([coveredBy]);
          }
        }
      }
    }
  });
});
