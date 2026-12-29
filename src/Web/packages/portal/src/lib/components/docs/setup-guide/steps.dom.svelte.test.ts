import { existsSync } from "node:fs";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";
import { screenAt } from "./app-screens.js";
import { planOf, readAnswers } from "./answers.js";
import { matrix } from "./matrix.js";
import { planFor, systemOptions, type ChapterId, type PlanStep } from "./plan.js";
import { PRODUCTS, product } from "./products.js";
import { DISPLAYS, PLACE_IDS } from "./questions.svelte.js";
import {
  chapterLimits,
  communityOf,
  deviceText,
  stepProduct,
  stepText,
  type StepReader,
} from "./steps.svelte.js";
import { limitText, needText } from "./text.svelte.js";
import type { Answers, StepText } from "./types.js";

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
    ["hosted", "self-hosted"].flatMap((hosting) =>
      ["self", "helper"].flatMap((who) =>
        devices.map((device) =>
          planOf(
            readAnswers({
              ...base,
              glucose: ["dexcom-g7"],
              start: [start],
              hosting: [hosting],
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
const actionsOf = ({ action, fixes, stops = [] }: StepText) => [
  ...(action ? [action] : []),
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
      [`content${href}.svx`, `content${href}/index.svx`, `routes${href}/+page.svelte`].some(
        (file) => existsSync(resolve(src, file))
      );
    for (const { step, text } of all) {
      for (const action of actionsOf(text)) {
        if ("path" in action) expect(screenAt(action.path), step.id).toBeDefined();
        else expect(docs(action.href), `${step.id}: ${action.href}`).toBe(true);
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

it("has a label for each need and limit of a product", () => {
  for (const { id } of PRODUCTS) {
    const { needs, limits, name } = product(id);
    for (const need of needs) expect(needText(need, name)).not.toBe("");
    for (const limit of limits) expect(limitText(limit)).not.toBe("");
  }
  expect(stepProduct({ id: "x", kind: "open-site" }).name).toBe("Nocturne");
});
