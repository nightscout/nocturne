import { existsSync, globSync, readFileSync } from "node:fs";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { TOKEN_APPS, type TokenApp, type TokenAppId } from "@nocturne/app/constants/token-apps";
import { describe, expect, it } from "vitest";
import { permissionRows } from "../known-client-rows.js";
import { INSTALL_PLACE_IDS } from "../install/guide-ids.js";
import { screenAt } from "./app-screens.js";
import { planOf, readAnswers } from "./answers.js";
import { matrix } from "./matrix.js";
import { planFor, systemOptions, type ChapterId, type PlanStep } from "./plan.js";
import { PRODUCTS, product } from "./products.js";
import { DISPLAYS, PLACE_IDS } from "./questions.svelte.js";
import {
  alarmSources,
  chapterLimits,
  chapterNeeds,
  chapterReason,
  chapterResult,
  communityOf,
  deviceText,
  stepProduct,
  stepText,
  type StepReader,
} from "./steps.svelte.js";
import { chapterTitle, limitText, needText } from "./text.svelte.js";
import { STEP_SCREENSHOTS, type Answers, type StepText } from "./types.js";
import manifest from "@nocturne/screenshots/manifest.json";

const SELF: StepReader = { asker: { self: true, name: "" } };
const src = resolve(dirname(fileURLToPath(import.meta.url)), "../../../..");

/** Every step that a person can get, with its chapter. */
function everyStep(): { step: PlanStep; chapter: ChapterId }[] {
  const base: Answers = {
    places: [...PLACE_IDS],
    displays: Object.values(DISPLAYS).flat(),
    people: ["family", "clinic"],
    insulin: ["pump"],
  };
  const devices: Answers[] = [
    ...matrix.pumps.flatMap(({ id }) =>
      systemOptions(id).map((system) => ({ pump: [id], runner: [system.id] }))
    ),
    ...matrix.sensors.map(({ id }) => ({ glucose: [id], insulin: ["pen"] })),
    { glucose: ["meter"], insulin: ["pen"] },
    { insulin: ["pen"] },
  ];
  const plans = ["new", "nightscout", "nocturne", "both"].flatMap((start) =>
    // Each server has steps of its own.
    [["hosted"], ...INSTALL_PLACE_IDS.map((server) => ["self-hosted", server])].flatMap(
      ([hosting, server]) =>
        ["self", "helper"].flatMap((who) =>
          devices.map((device) =>
            planOf(
              readAnswers({
                ...base,
                glucose: ["dexcom-g7"],
                start: [start],
                hosting: [hosting],
                server: [server],
                who: [who],
                ...device,
              }),
              []
            )
          )
        )
    )
  );
  // What no question of the guide selects yet.
  const rest = PRODUCTS.map(({ id }) =>
    planFor({ start: "new", hosting: "self-hosted", hasSite: true, products: [id] })
  );
  const found = new Map<string, { step: PlanStep; chapter: ChapterId }>();
  for (const { chapters } of [...plans, ...rest]) {
    for (const { id: chapter, steps } of chapters) {
      for (const step of steps) found.set(`${chapter} ${step.id}`, { step, chapter });
    }
  }
  return [...found.values()];
}

const all = everyStep().map(({ step, chapter }) => ({
  step,
  chapter,
  text: stepText(step, chapter, SELF),
}));
const actionsOf = ({ action, ways = [], fixes, stops = [] }: StepText) => [
  ...(action ? [action] : []),
  ...ways.map((way) => way.action),
  ...[...fixes, ...stops.flatMap((stop) => stop.fixes)].flatMap((fix) => fix.action ?? []),
];

describe("every step", () => {
  it("is found here", () => {
    expect(new Set(all.map(({ step }) => step.kind)).size).toBeGreaterThan(35);
  });

  it("has one instruction, what the person then sees, and help", () => {
    for (const { step, text } of all) {
      const asksPeople = step.kind === "check-nobody-uses-nightscout";
      expect(text.title, step.id).not.toBe("");
      expect(text.body.length, step.id).toBeGreaterThan(0);
      expect(text.sees, step.id).not.toBe("");
      const help = text.fixes.length + (text.stops?.length ?? 0);
      expect(help > 0, step.id).toBe(!asksPeople);
      expect(deviceText(text.device, SELF, "x"), step.id).not.toBe("");
    }
  });

  it("opens a screen that is in the list, or a page of the docs that is there", () => {
    const docs = (href: string) =>
      [".svx", "/index.svx", "/+page.svelte"]
        .map((end) => `${end.startsWith("/+") ? "routes" : "content"}${href.split("#")[0]}${end}`)
        .some((file) => existsSync(resolve(src, file)));
    for (const { step, text } of all) {
      for (const action of actionsOf(text)) {
        if ("path" in action) expect(screenAt(action.path), step.id).toBeDefined();
        else if ("href" in action)
          expect(docs(action.href), `${step.id}: ${action.href}`).toBe(true);
      }
    }
  });

  it("names its product, so that two products do not look the same", () => {
    const titles = all
      .filter(({ step }) => step.product && step.kind !== "check-glucose")
      .filter(({ step }) => step.kind !== "prepare" && !/setup|first-run/.test(step.kind))
      .map(({ step, text }) => [`${step.kind} ${text.title} ${text.sees}`, step.product] as const);
    const seen = new Map<string, unknown>();
    for (const [title, id] of titles) {
      expect(seen.get(title) ?? id, title).toBe(id);
      seen.set(title, id);
    }
  });

  it("has no name in the parts that a person can copy for others", () => {
    const named: StepReader = { asker: { self: false, name: "Zebedee" }, phone: "iphone" };
    for (const { step, chapter } of all) {
      const { title, sees, fixes, stops = [] } = stepText(step, chapter, named);
      const parts = [title, sees, ...fixes.map((f) => f.problem), ...stops.map((s) => s.where)];
      expect(parts.join(" "), step.id).not.toContain("Zebedee");
    }
  });

  it("asks for no secret in the guide itself", () => {
    for (const { step, text } of all.filter(
      ({ step: { need } }) => need && need !== "app-shows-glucose"
    )) {
      expect(text.body.join(" "), step.id).toMatch(/Do not enter|follower/);
    }
  });
});

describe("a picture on a step", () => {
  it("is a drawing without digits, or a screenshot that somebody looked at", () => {
    const shown = all.flatMap(({ text: { picture } }) =>
      picture?.kind === "screenshot" ? [picture.id] : []
    );
    expect(new Set(shown)).toEqual(new Set(STEP_SCREENSHOTS));
  });

  it("shows what its step asks for, where a different state looks almost the same", () => {
    const altOf = (kind: PlanStep["kind"], id?: PlanStep["product"]) => {
      const { picture } = stepText({ id: "x", kind, product: id }, "site", SELF);
      return picture?.kind === "screenshot" ? manifest[picture.id].alt : undefined;
    };
    expect(altOf("turn-on-connector", "dexcom")).toContain("with its switch on");
    expect(altOf("turn-on-public-link")).toMatch(/Blood glucose is the only.*last 24 hours/);
    expect(altOf("add-channel", "webhook")).toContain("a Webhook entry");
    expect(altOf("add-channel", "discord")).toBeUndefined();
  });

  it("is never a page of the app, whose sidebar has the number of a reading", () => {
    const { width, height } = manifest["connections-list"].variants.dark;
    for (const id of STEP_SCREENSHOTS) {
      for (const variant of Object.values(manifest[id].variants)) {
        expect([variant.width, variant.height], id).not.toEqual([width, height]);
      }
    }
  });
});

describe("a sign-in in Nocturne", () => {
  /** The connectors whose form has a server or a region, from their own configuration. */
  const withServer = globSync("*/Configurations/*ConnectorConfiguration.cs", {
    cwd: resolve(src, "../../../../Connectors"),
  }).flatMap((file) => {
    const code = readFileSync(resolve(src, "../../../../Connectors", file), "utf8");
    if (!/ConnectorPropertyKey\.(Server|Region)\b/.test(code)) return [];
    const source = /ConnectSource = ConnectSource\.(\w+)/.exec(code)?.[1].toLowerCase();
    return PRODUCTS.filter(({ id }) => id === source).map(({ id }) => id);
  });

  it("names the server or the region of each connector that has one", () => {
    expect(withServer).toEqual(expect.arrayContaining(["dexcom", "librelinkup", "tandem"]));
    for (const id of withServer) {
      const text = (kind: PlanStep["kind"]) =>
        stepText({ id: "x", kind, product: id }, "site", SELF);
      const asked = text("connect-in-setup").asked?.find(
        ({ asks }) => asks === "Configure your connection"
      );
      expect(asked?.answer, id).toMatch(/server|region/);
      const { body, fixes } = text("enter-account");
      expect(body.join(" "), id).toMatch(/server|region/);
      expect(fixes[0].fix, id).toMatch(/server or the region/);
    }
    const twiist = stepText({ id: "x", kind: "enter-account", product: "twiist" }, "insulin", SELF);
    expect(JSON.stringify(twiist)).not.toMatch(/server|region/);
  });

  it("opens the page of its connector", () => {
    for (const kind of ["enter-account", "turn-on-connector"] as const) {
      const { action } = stepText({ id: "x", kind, product: "glooko" }, "insulin", SELF);
      expect(action).toMatchObject({ path: "/settings/connectors/glooko" });
    }
  });
});

describe("the alarms of the devices", () => {
  const alarms = (list?: StepReader["alarms"]) => alarmSources({ ...SELF, alarms: list });

  it("are named only for what the person has, and never when an answer is open", () => {
    expect(alarms(["sensor"])).toBe("the sensor");
    expect(alarms(["sensor", "pump"])).toBe("the sensor and the pump");
    expect(alarms(["sensor", "pump", { app: "Loop" }])).toContain("Loop");
    expect(alarms([])).toBe("your devices");
    expect(alarms()).toBe("your devices");
    const step: PlanStep = { id: "x", kind: "keep-device-alarms" };
    const text = stepText(step, "alerts", { ...SELF, alarms: ["sensor"] });
    // A receiver and a pump have alarms too, and not each person has a phone.
    const sam = { asker: { self: false, name: "Sam" }, phone: "none" } as const;
    expect(deviceText(text.device, sam)).toBe("On Sam's devices");
    expect(`${text.body.join(" ")} ${text.sees}`).not.toMatch(/pump|loop/i);
  });
});

it("sets LoopFollow up on its own phone, with a token that has the access it needs", () => {
  const { steps } = planFor({
    start: "nightscout",
    hosting: "hosted",
    products: ["loopfollow"],
  }).chapters.find(({ id }) => id === "followers")!;
  expect(steps.map(({ kind }) => kind)).toEqual(["create-app-token", "enter-site-in-app"]);
  const [token, enter] = steps.map((step) => stepText(step, "followers", SELF));
  expect(token.body.join(" ")).toContain("All permissions");
  expect(token.body.join(" ")).toContain("Full access");
  expect(token.body.join(" ")).not.toContain("only read");
  expect(enter.device).toBe("viewer");
  const loop = stepText({ id: "x", kind: "create-app-token", product: "loop" }, "glucose", SELF);
  expect(loop.body.join(" ")).not.toContain("All permissions");
});

describe("a token for one app", () => {
  const steps = all.flatMap(({ step, text }) =>
    step.product !== undefined && step.product in TOKEN_APPS && /-token$/.test(step.kind)
      ? [{ id: step.product as TokenAppId, step, text }]
      : []
  );
  const ids = Object.keys(TOKEN_APPS);
  /** The rows that a text sets, in the words of the box. */
  const setIn = (text: string) =>
    [...text.matchAll(/([A-Z][\w &]*) is set to ([A-Z][a-z]+(?: & write| access)?)/g)].map(
      ([, permission, level]) => ({ permission, level })
    );

  it("is in the guide for each app of the list, and the read step has no app without one", () => {
    expect(new Set(steps.map(({ id }) => id))).toEqual(new Set(ids));
    for (const { step } of all.filter(({ step: { kind } }) => kind === "create-read-token")) {
      expect(ids, step.id).toContain(step.product);
    }
  });

  it("has the same label and the same access in the step, the link and the picture", () => {
    for (const { id, text } of steps) {
      const { label, scopes }: TokenApp = TOKEN_APPS[id];
      const rows = permissionRows(scopes).map(({ permission, level }) => ({ permission, level }));
      expect(rows.length, id).toBe(scopes.length);
      expect(product(id).name).toBe(label);

      expect(text.body[0], id).toContain(`The label is ${label},`);
      expect(setIn(text.body[0]), id).toEqual(rows);

      expect(text.picture, id).toMatchObject({ kind: "screenshot", id: `api-token-${id}` });
      const { alt } = manifest[`api-token-${id}`];
      expect(alt, id).toContain(`The label is ${label}.`);
      expect(setIn(alt), id).toEqual(rows);

      expect(text.action, id).toMatchObject({ path: `/settings/connectors?create-token=${id}` });
    }
  });

  it("says that it only reads where it does, and what nobody could confirm", () => {
    for (const { id, step, text } of steps) {
      const { scopes, confirmed }: TokenApp = TOKEN_APPS[id];
      const readsOnly = scopes.every((scope) => scope.endsWith(".read"));
      expect(step.kind === "create-read-token", id).toBe(readsOnly);
      expect(text.title.includes("only read"), id).toBe(readsOnly);
      expect(text.body.join(" ").includes("could not confirm"), id).toBe(!confirmed);
    }
  });

  it("explains no way to the box, which the link opens", () => {
    for (const { id, text } of steps) {
      expect(JSON.stringify(text), id).not.toMatch(/Add a connection|Set up manually/);
    }
  });

  it("asks for the smallest access for an app that the list does not have", () => {
    const text = stepText({ id: "x", kind: "create-read-token" }, "followers", SELF);
    expect(text.picture).toBeUndefined();
    expect(text.body[0]).toContain("set Blood glucose to Read");
    expect(text.body.join(" ")).toContain("could not confirm");
    expect(text.action).toMatchObject({ path: "/settings/connectors?create-token=other" });
    expect(ids).not.toContain("other");
  });
});

it("says to keep the file with the keys on the route whose installer writes it there", () => {
  const installer = readFileSync(resolve(src, "../../../../../deploy/install/install.sh"), "utf8");
  expect(installer).toContain("INSTALL_DIR=/opt/nocturne\n");
  expect(installer).toMatch(/GENERATED_SECRETS=\(.*DATA_PROTECTION_KEY/);
  const { steps } = planFor({
    start: "new",
    hosting: "self-hosted",
    server: "linux",
  }).chapters.find(({ id }) => id === "get-ready")!;
  const { body } = stepText(steps.at(-1)!, "get-ready", SELF);
  const key = body.findIndex((line) => line.includes("instance key"));
  expect(body[key + 1]).toContain("keep a copy of /opt/nocturne/.env");
  expect(body[key + 1]).toContain("not with the database backups");
});

describe("a part of the plan", () => {
  it("says where the insulin comes from, with the account that it needs", () => {
    const insulin = (
      pump: "omnipod-5" | "tslim-x2",
      system: "SmartAdjust" | "Control-IQ" | "loop"
    ) =>
      planFor({ start: "new", hosting: "hosted", sensor: "dexcom-g7", pump, system }).chapters.find(
        ({ id }) => id === "insulin"
      )!;
    const reader = { ...SELF, pump: "Omnipod 5" };
    const part = insulin("omnipod-5", "SmartAdjust");
    expect(chapterReason(part, reader)).toBe(
      "The data of the Omnipod 5 goes to Glooko. Nocturne reads it there."
    );
    expect(chapterNeeds(part)).toEqual([
      { of: undefined, needs: [needText("glooko-account", "Glooko")] },
    ]);
    expect(chapterReason(insulin("tslim-x2", "Control-IQ"), reader)).toContain("Tandem");
    expect(chapterReason(insulin("omnipod-5", "loop"), reader)).toBeUndefined();
  });

  it("has a result of its own for each source", () => {
    const results = (id: ChapterId) =>
      (["dexcom-g7", "libre2", "eversense-e3", "simplera-sync"] as const).map((sensor) =>
        chapterResult(
          planFor({ start: "new", hosting: "hosted", sensor }).chapters.find(
            (chapter) => chapter.id === id
          )!,
          SELF
        )
      );
    for (const id of ["get-ready", "site"] as const) expect(new Set(results(id)).size).toBe(4);
    for (const { step } of all.filter(({ step: { kind } }) => kind === "prepare")) {
      const result = chapterResult({ id: "get-ready", steps: [step], optional: false }, SELF);
      expect(result, step.id).not.toBe("");
    }
  });
});

describe("a step on the phone of the person with the sensor", () => {
  const step = planFor({ start: "new", hosting: "hosted", sensor: "dexcom-g7" }).chapters[0]
    .steps[0];

  it("says whose phone it is", () => {
    const { device } = stepText(step, "get-ready", SELF);
    expect(device).toBe("wearer");
    const other = { self: false, name: "Sam" };
    expect(deviceText(device, { asker: other, phone: "iphone" })).toBe("On Sam's iPhone");
    expect(deviceText(device, { asker: { ...other, name: "" } })).toBe("On their phone");
    expect(deviceText(device, { ...SELF, phone: "android" })).toBe("On your Android phone");
  });

  it("says that a receiver is not sufficient, to a person who has no phone", () => {
    const lines = (phone?: "iphone" | "none") =>
      stepText(step, "get-ready", { ...SELF, phone }).body.length;
    expect(lines("none")).toBe(lines("iphone") + 1);
  });
});

describe("the first reading", () => {
  const sees = (id: PlanStep["product"]) =>
    stepText({ id: "x", kind: "check-glucose", product: id }, "first-reading", SELF).sees;

  it("counts only with the number and the time of now", () => {
    for (const id of ["dexcom", "librelinkup", "loop", "nightscout"] as const) {
      expect(sees(id), id).toContain("same");
      expect(sees(id), id).toContain("time");
    }
    expect(sees("loop")).toContain("Loop");
    expect(sees("glooko")).toContain("hours old");
  });
});

it("tests the alerts in the step that makes them, because a test also saves them", () => {
  const { steps } = planFor({ start: "new", hosting: "hosted", sensor: "dexcom-g7" }).chapters.find(
    ({ id }) => id === "alerts"
  )!;
  expect(steps.map(({ kind }) => kind)).toEqual(["keep-device-alarms", "make-alert-rule"]);
  const text = stepText(steps[1], "alerts", SELF);
  expect(text.body.join(" ")).toContain("Send a test alert");
  expect(text.sees).toContain("The test alert arrived");
});

describe("Nocturne's own setup", () => {
  const setup = (answers: Answers, reader: StepReader = SELF) => {
    const plan = planOf(readAnswers({ hosting: ["hosted"], ...answers }), []);
    const steps = plan.chapters.find(({ id }) => id === "site")!.steps;
    const step = steps.find(({ kind }) => /in-setup$/.test(kind))!;
    return { kinds: steps.map(({ kind }) => kind), text: stepText(step, "site", reader) };
  };

  it("is one step that lists what Nocturne asks, with the answer of this person", () => {
    const { kinds, text } = setup({ glucose: ["dexcom-g7"] }, { ...SELF, who: "caregiver" });
    expect(kinds).toEqual(["sign-up-provider", "open-site", "connect-in-setup"]);
    expect(text.asked?.map(({ asks }) => asks)).toEqual([
      "Who is Nocturne for?",
      "How are you arriving?",
      "Glucose units and time",
      "Connect a data source",
      "Configure your connection",
      "You are in.",
    ]);
    expect(text.asked?.[0].answer).toContain("Someone I care for");
    expect(text.asked?.[3].answer).toContain("Dexcom");
    expect(text.stops?.length).toBeGreaterThan(2);
  });

  it("leads back to the tab of the setup", () => {
    for (const answers of [
      { glucose: ["dexcom-g7"] },
      { glucose: ["meter"] },
      { start: ["nightscout"] },
    ]) {
      expect(setup(answers).text.action).toMatchObject({ path: "/setup", setup: "go-on" });
    }
  });

  it("answers the question about the plan of the link only when the button brings one", () => {
    const source = (carries: boolean) =>
      setup({ glucose: ["dexcom-g7"] }, { ...SELF, carries }).text.asked!.find(
        ({ asks }) => asks === "Connect a data source"
      )!.answer;
    const app = resolve(import.meta.dirname, "../../../../../../app/src/lib");
    const badge = readFileSync(resolve(app, "setup-plan/PlanBadge.svelte"), "utf8");
    expect(badge).toContain("From your plan");
    expect(source(true)).toContain("below “From your plan”");
    expect(source(false)).toContain("below “Cloud services”");
    // A release that does not know the plan has only the two other lists.
    for (const answers of [{ glucose: ["dexcom-g7"] }, { glucose: ["libre2"] }]) {
      const said = (carries: boolean) => JSON.stringify(setup(answers, { ...SELF, carries }).text);
      expect(said(true).split("“From your plan”")).toHaveLength(3);
      expect(said(false)).not.toMatch(/from your (?:plan|link)/i);
      expect(said(false)).toContain("two lists: “Cloud services” and “Phone apps”");
    }
    const first = (reader: StepReader) => setup({ glucose: ["dexcom-g7"] }, reader).text.asked![0];
    expect(first({ ...SELF, carries: true }).asks).toBe("Use the plan from your link?");
    expect(first(SELF).asks).toBe("Who is Nocturne for?");
  });

  it("calls the import what Nocturne calls it", () => {
    const asks = (asker: StepReader["asker"]) =>
      setup({ start: ["nightscout"] }, { asker }).text.asked!.at(-1)!.asks;
    expect(asks({ self: true, name: "" })).toBe("Bringing your history across");
    expect(asks({ self: false, name: "Sam" })).toBe("Bringing Sam's history across");
    expect(asks({ self: false, name: "" })).toBe("Bringing the history across");
  });

  it("goes over to the phone for an app, and back to its end", () => {
    const loop = { glucose: ["dexcom-g7"], insulin: ["pump"], pump: ["omnipod-5"] };
    expect(setup({ ...loop, runner: ["loop"] }).kinds.slice(2)).toEqual([
      "connect-in-setup",
      "enter-site-in-app",
      "finish-first-run",
    ]);
    expect(setup({ ...loop, runner: ["rockit"] }).kinds.slice(2)).toEqual([
      "connect-in-setup",
      "scan-code",
      "finish-first-run",
    ]);
  });
});

it("speaks of the key that Nocturne shows: one in the setup, and a token after it", () => {
  const step: PlanStep = {
    id: "loop/enter-site-in-app",
    kind: "enter-site-in-app",
    product: "loop",
  };
  expect(stepText(step, "site", SELF).body[0]).toContain("API key");
  expect(stepText(step, "glucose", SELF).body[0]).not.toContain("API key");
  const scan: PlanStep = { id: "rockit/scan-code", kind: "scan-code", product: "rockit" };
  expect(stepText(scan, "site", SELF).action).toBeUndefined();
  expect(stepText(scan, "glucose", SELF).action).toBeDefined();
});

describe("the community for a step", () => {
  const community = (kind: PlanStep["kind"], id?: PlanStep["product"]) => {
    const step: PlanStep = { id: "x", kind, product: id };
    return communityOf(step, stepText(step, "insulin", SELF));
  };

  it("is the one of the AID app for a step in that app", () => {
    for (const id of ["loop", "trio", "aaps"] as const) {
      const own = community("enter-site-in-app", id);
      expect(own.ofApp, id).toBeDefined();
      expect(own.href).toMatch(/^https:/);
      expect(own.href).not.toBe(community("check-active", id).href);
    }
  });

  it("is Nocturne's for all the other steps", () => {
    const nocturne = community("check-glucose", "dexcom");
    expect(nocturne.ofApp).toBeUndefined();
    for (const id of ["loop", "xdrip", "iaps", "sugarpixel"] as const) {
      expect(community("create-app-token", id)).toEqual(nocturne);
    }
    expect(community("enter-site-in-app", "sugarpixel")).toEqual(nocturne);
  });
});

it("says which product has a limit, and gives no product to a limit of the plan", () => {
  const chapter = (id: ChapterId, more: Partial<Parameters<typeof planFor>[0]>) =>
    planFor({ start: "new", hosting: "hosted", sensor: "dexcom-g7", ...more }).chapters.find(
      (other) => other.id === id
    )!;
  const [ofScreen] = chapterLimits(chapter("followers", { products: ["clock", "sugarpixel"] }));
  expect(ofScreen).toMatch(/^SugarPixel: /);
  const [ofPlan] = chapterLimits(chapter("alerts", { sensor: "none" }));
  expect(ofPlan).toBe(limitText("no-glucose-alerts"));
});

it("leaves the product out of a limit when the part is about one product only", () => {
  const insulin = planFor({
    start: "nightscout",
    hosting: "hosted",
    sensor: "dexcom-g7",
    pump: "omnipod-5",
    system: "SmartAdjust",
  }).chapters.find(({ id }) => id === "insulin")!;
  expect(insulin.limits.length).toBeGreaterThan(1);
  expect(chapterLimits(insulin)).toEqual(insulin.limits.map(limitText));
});

describe("a person who sets it up for somebody else", () => {
  const PARENT: StepReader = {
    asker: { self: false, name: "" },
    who: "caregiver",
    alarms: ["sensor"],
    moves: true,
  };
  /** What belongs to the reader also then. A text about anything else says whose it is. */
  const THEIRS =
    /^(site|nocturne|own|new|server|domain|computer|proxmox|portainer|home assistant|router|region|card|plan|answers?|provider|password manager|account|clock|face|phone or computer|discord|slack|telegram|whatsapp)\b/i;
  /** Each "your" that is not about the reader. The words of Nocturne itself stand in quotes. */
  const wrong = (text: string) =>
    [...text.replace(/“[^”]*”/g, "").matchAll(/\byours?\b\s*([^.,]*)/gi)]
      .filter(([, what]) => !THEIRS.test(what))
      .map(([found]) => found);

  it("never reads that the glucose, the devices or the data are their own", () => {
    for (const { step, chapter } of all) {
      const { title, body, sees, calm, asked, fixes, stops } = stepText(step, chapter, PARENT);
      // A question that Nocturne asks is in its own words.
      const said = JSON.stringify([
        title,
        body,
        sees,
        calm,
        asked?.map((a) => a.answer),
        fixes,
        stops,
      ]);
      expect(wrong(said), step.id).toEqual([]);
    }
    for (const id of new Set(all.map(({ chapter }) => chapter))) {
      const steps = all.filter(({ chapter }) => chapter === id).map(({ step }) => step);
      const part = { id, steps, needs: PRODUCTS.flatMap(({ needs }) => needs), limits: [] };
      for (const optional of [true, false]) {
        for (const some of [steps, []]) {
          expect(wrong(chapterResult({ id, steps: some, optional }, PARENT)), id).toEqual([]);
        }
      }
      expect(
        wrong(
          chapterNeeds(part)
            .flatMap(({ needs }) => needs)
            .join(". ")
        ),
        id
      ).toEqual([]);
      for (const moves of [true, false]) expect(wrong(chapterTitle(id, moves))).toEqual([]);
    }
    for (const limit of PRODUCTS.flatMap(({ limits }) => limits)) {
      expect(wrong(limitText(limit)), limit).toEqual([]);
    }
  });

  it("gets the same words for the alarms at the end of the part as in its step", () => {
    const alarms = planFor({ start: "new", sensor: "none" }).chapters.find(
      ({ id }) => id === "alerts"
    )!;
    const { sees } = stepText(alarms.steps[0], "alerts", PARENT);
    expect(sees).toBe("The alarms of the sensor are on.");
    expect(chapterResult(alarms, PARENT)).toBe(sees);
  });
});

it("has a label for each need and limit of a product", () => {
  for (const { id } of PRODUCTS) {
    const { needs, limits, name } = product(id);
    for (const need of needs) expect(needText(need, name)).not.toBe("");
    for (const limit of limits) expect(limitText(limit)).not.toBe("");
  }
  expect(stepProduct({ id: "x", kind: "open-site" }).name).toBe("Nocturne");
});
