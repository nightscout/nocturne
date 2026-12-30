import * as catalog from "osaid-compatibility-matrix";
import { describe, expect, it } from "vitest";
import { planOf, readAnswers, selectedOptions } from "./answers.js";
import { matrix, readMatrix } from "./matrix.js";
import { systemOptions } from "./plan.js";
import { PRODUCTS, onlyPhone } from "./products.js";
import { DISPLAYS, PEOPLE, PLACE_IDS, answerElsewhere, question } from "./questions.svelte.js";
import { QUESTION_IDS, type Answers, type QuestionId } from "./types.js";

const ME: Answers = { who: ["self"], start: ["new"], glucose: ["dexcom-g7"], hosting: ["hosted"] };
const reading = (answers: Answers) => readAnswers({ ...ME, ...answers });
const idsOf = (answers: Answers, done: string[] = []) =>
  planOf(reading(answers), done).chapters.flatMap(({ steps }) => steps.map(({ id }) => id));

describe("the questions that apply", () => {
  it("start with these, and come in the order of the guide", () => {
    expect(readAnswers({}).questions).toEqual([
      "who",
      "start",
      "glucose",
      "phone",
      "insulin",
      "places",
      "people",
      "chat",
      "hosting",
    ]);
  });

  it.each<[QuestionId, Answers, Answers]>([
    ["phone", {}, { glucose: ["meter"] }],
    ["pump", { insulin: ["pump"] }, { insulin: ["pen"] }],
    ["runner", { insulin: ["pump"], pump: ["omnipod-5"] }, { insulin: ["pump"] }],
    [
      "runner",
      { insulin: ["pump"], pump: ["omnipod-5"] },
      { insulin: ["pen"], pump: ["omnipod-5"] },
    ],
    ["displays", { places: ["bed"] }, {}],
    ["hosting", {}, { start: ["nocturne"] }],
    ["hosting", {}, { start: ["both"] }],
    ["server", { hosting: ["self-hosted"] }, { hosting: ["hosted"] }],
    ["server", { hosting: ["self-hosted"] }, { start: ["nocturne"], hosting: ["self-hosted"] }],
  ])("ask %s only when an earlier answer needs it", (id, asked, not) => {
    expect(reading(asked).questions).toContain(id);
    expect(reading(not).questions).not.toContain(id);
  });
});

describe("the plan of the answers", () => {
  it("is for the person, their site and Nightscout", () => {
    expect(reading({}).selections).toMatchObject({ start: "new", hasSite: false });
    expect(reading({ start: ["nightscout"] }).selections).toMatchObject({
      start: "nightscout",
      hasSite: false,
    });
    expect(reading({ start: ["nocturne"] }).selections).toMatchObject({
      start: "new",
      hasSite: true,
    });
    expect(reading({ start: ["both"] }).selections).toMatchObject({
      start: "nightscout",
      hasSite: true,
    });
  });

  it("tells no answer from no pump, and a meter from no answer", () => {
    expect(reading({}).selections.pump).toBeUndefined();
    expect(reading({ insulin: ["pump"] }).selections.pump).toBeUndefined();
    expect(reading({ insulin: ["pen"] }).selections.pump).toBe("none");
    expect(reading({ insulin: ["none"], pump: ["twiist"] }).selections.pump).toBe("none");
    expect(reading({ glucose: [] }).selections.sensor).toBeUndefined();
    expect(reading({ glucose: ["meter"] }).selections.sensor).toBe("none");
  });

  it("uses an answer only while it applies, and keeps it for later", () => {
    const loop = { insulin: ["pump"], pump: ["omnipod-5"], runner: ["loop"] };
    expect(reading(loop).selections.system).toBe("loop");
    expect(reading({ ...loop, pump: ["tslim-x2"] }).selections.system).toBeUndefined();
    expect(reading({ ...loop, insulin: ["pen"] }).selections.system).toBeUndefined();
    const bed = { places: ["bed"], displays: ["clock", "loopfollow"] };
    expect(reading(bed).selections.products).toEqual(["clock"]);
    expect(reading({ ...bed, places: ["phone", "bed"] }).selections.products).toEqual([
      "loopfollow",
      "clock",
    ]);
  });

  it("ignores what the guide does not offer, such as an answer of an older guide", () => {
    const odd = { glucose: ["dexcom-g4"], insulin: ["pump"], pump: ["x"], people: ["aliens"] };
    const { selections } = reading(odd);
    expect(selections).toMatchObject({ sensor: undefined, pump: undefined, products: [] });
    expect(selectedOptions(reading(odd), odd, "glucose")).toEqual([]);
  });

  describe("with a meter and no sensor", () => {
    const treatments: Answers[] = [
      { insulin: ["pen"] },
      ...matrix.pumps.flatMap(({ id }) =>
        systemOptions(id).map((system) => ({ insulin: ["pump"], pump: [id], runner: [system.id] }))
      ),
    ];
    const plans = (start: string) =>
      treatments.map((answers) =>
        planOf(reading({ start: [start], glucose: ["meter"], ...answers }), [])
      );

    it.each(["new", "nocturne"])("%s: the first value is one that a person enters", (start) => {
      for (const plan of plans(start)) {
        const first = plan.chapters.find(({ id }) => id === "first-reading")!;
        expect(first.steps.map(({ kind }) => kind)).toEqual(["enter-meter-value"]);
        expect(plan.safeToStopAfter).toBe("first-reading");
        expect(plan.chapters.some(({ id }) => id === "glucose")).toBe(false);
      }
    });

    it.each(["new", "nightscout", "nocturne", "both"])("%s: promises no glucose alert", (start) => {
      for (const plan of plans(start)) {
        const alerts = plan.chapters.find(({ id }) => id === "alerts")!;
        expect(alerts.limits).toEqual(["no-glucose-alerts"]);
        expect(alerts.steps.map(({ kind }) => kind)).toEqual(["keep-device-alarms"]);
        expect(plan.chapters.flatMap(({ asks }) => asks)).not.toContain("sensor");
        const kinds = plan.chapters.flatMap(({ steps }) => steps.map(({ kind }) => kind));
        expect(kinds.filter((kind) => /alert-rule|add-channel|check-alerts/.test(kind))).toEqual(
          []
        );
        // The step that opens the move away from Nightscout says it too.
        for (const chapter of plan.chapters) {
          if (chapter.steps.some(({ kind }) => kind === "check-nobody-uses-nightscout")) {
            expect(chapter.limits).toContain("no-glucose-alerts");
          }
        }
        const off = plan.chapters.find(({ id }) => id === "turn-off-nightscout");
        if (off && off.steps.length > 0) expect(off.limits).toEqual(["no-glucose-alerts"]);
      }
    });

    it("says so where a person selects it", () => {
      const meter = question("glucose", reading({}).asker).options.find(({ id }) => id === "meter");
      expect(meter?.description).toBeTruthy();
    });
  });

  it("promises no glucose alert for a sensor that Nocturne cannot read", () => {
    const alerts = (start: string) =>
      planOf(reading({ start: [start], glucose: ["dexcom-one-plus"] }), []).chapters.find(
        ({ id }) => id === "alerts"
      )!;
    expect(alerts("new").limits).toEqual(["no-glucose-alerts"]);
    expect(alerts("new").steps.map(({ kind }) => kind)).toEqual(["keep-device-alarms"]);
    // Nightscout brings its readings.
    expect(alerts("nightscout").limits).toEqual([]);
  });

  it("asks for the app of a sensor that no account has, on the phone of the person", () => {
    const later = readMatrix({
      ...catalog,
      sensors: catalog.sensors.map((sensor) =>
        sensor.id === "dexcom-one-plus"
          ? { ...sensor, apps: [{ app: "xdrip" }, { app: "xdrip4ios" }] }
          : sensor
      ),
    });
    const read = (more: Answers) =>
      readAnswers({ ...ME, glucose: ["dexcom-one-plus"], ...more }, "", later);
    expect(reading({ glucose: ["dexcom-one-plus"] }).questions).not.toContain("app");
    expect(read({}).questions).toContain("app");
    expect(read({}).asker.sensorApps).toEqual(["xdrip", "xdrip4ios"]);
    expect(read({ phone: ["android"] }).asker.sensorApps).toEqual(["xdrip"]);
    expect(read({ app: ["xdrip"] }).selections.products).toEqual(["xdrip"]);
    // Without an app for this phone, the question still has its answers.
    expect(read({ phone: ["none"] }).asker.sensorApps).toEqual(["xdrip", "xdrip4ios"]);
    // The question stays, so that a person can change its answer.
    expect(read({ app: ["xdrip"] }).questions).toContain("app");
    expect(reading({ app: ["xdrip"] }).selections.products).toEqual([]);
  });
});

describe("the options", () => {
  const all = (answers: Answers, id: QuestionId) =>
    question(id, reading(answers).asker).options.map((option) => option.id);

  it("are every sensor and pump of the matrix, and a meter", () => {
    expect(all({}, "glucose")).toEqual([...matrix.sensors.map(({ id }) => id), "meter"]);
    expect(all({ insulin: ["pump"] }, "pump")).toEqual(matrix.pumps.map(({ id }) => id));
  });

  it("have places before products: beside the bed gives the Clock and SugarPixel", () => {
    expect(all({}, "places")).toEqual([...PLACE_IDS]);
    expect(all({ places: ["bed"] }, "displays")).toEqual(["clock", "sugarpixel"]);
  });

  it("reach every way to see glucose that has steps", () => {
    const reached = [...Object.values(DISPLAYS).flat(), ...Object.values(PEOPLE)];
    const views = PRODUCTS.filter(({ role, support }) => role === "view" && support !== "not-yet");
    // A page that anyone can open is a choice for Nocturne's own sharing page, with its warning.
    expect(views.map(({ id }) => id).filter((id) => !reached.includes(id))).toEqual([
      "public-link",
    ]);
  });

  it("have a title and an own id in every question", () => {
    const answers = { insulin: ["pump"], pump: ["omnipod-5"], places: [...PLACE_IDS] };
    for (const id of QUESTION_IDS.filter((other) => other !== "app")) {
      const { options, title, help } = question(id, reading(answers).asker);
      expect(title).not.toBe("");
      expect(help.length).toBeGreaterThan(0);
      expect(options.length).toBeGreaterThan(1);
      expect(options.every((option) => option.title !== "")).toBe(true);
      expect(new Set(options.map((option) => option.id)).size).toBe(options.length);
    }
  });

  it("speak to the person, or of the person by name", () => {
    const title = (who: string, name: string) => {
      const { asker } = readAnswers({ who: [who] }, name);
      return question("glucose", asker).title;
    };
    expect(title("caregiver", "Sam")).toContain("Sam");
    expect(title("helper", "Sam")).toContain("Sam");
    // A name from before the person answered "Me" is not used.
    expect(title("self", "Sam")).not.toContain("Sam");
    expect(new Set([title("self", ""), title("helper", ""), title("helper", "Sam")]).size).toBe(3);
  });
});

it("says which phone an app is for, and nothing for an app of both", () => {
  const { asker } = reading({ insulin: ["pump"], pump: ["omnipod-dash"] });
  const texts = question("runner", asker).options.map(({ id, description }) => [id, description]);
  expect(Object.fromEntries(texts)).toMatchObject({
    loop: "An iPhone app",
    aaps: "An Android app",
  });
  expect(onlyPhone("clock")).toBeUndefined();
});

describe("a search at another question", () => {
  const { asker } = readAnswers({});
  const at = (query: string) => answerElsewhere("who", query, asker);

  it.each([
    ["Loop", "Loop", "runner"],
    ["trio", "Trio", "runner"],
    ["Omnipod", "Omnipod DASH", "pump"],
    ["SugarPixel", "SugarPixel", "displays"],
    ["alexa", "Alexa", "displays"],
    ["Abbott", "Libre 2", "glucose"],
  ] as const)("finds %s, also when an earlier answer has to come first", (query, title, id) => {
    const answers = { insulin: ["pump"], pump: ["omnipod-5"], places: [...PLACE_IDS] };
    expect(at(query)).toEqual({ title, question: question(id, readAnswers(answers).asker).title });
  });

  it("finds nothing that the guide does not have", () => {
    expect(at("zzz")).toBeUndefined();
  });
});

describe("a site that went through its first-run setup", () => {
  const [connect] = idsOf({}).filter((id) => id.endsWith("/connect-in-setup"));

  it("does not go through it again when the person changes the sensor", () => {
    expect(connect).toBeDefined();
    const before = idsOf({ glucose: ["libre3-plus"] });
    const after = idsOf({ glucose: ["libre3-plus"] }, [connect]);
    expect(before.some((id) => id.endsWith("/connect-in-setup"))).toBe(true);
    expect(after.some((id) => id.endsWith("/connect-in-setup"))).toBe(false);
    expect(after).toContain("librelinkup/add-connector");
  });

  it("keeps its finished part while the source is the same", () => {
    expect(idsOf({}, [connect])).toEqual(idsOf({}));
  });

  it("stays when the person skipped the sensor there and answers it later", () => {
    const skipped = idsOf({ glucose: [] }).filter((id) => id.endsWith("/skip-source-in-setup"));
    expect(skipped).toHaveLength(1);
    const later = idsOf({}, skipped);
    expect(later).toContain("dexcom/add-connector");
    expect(later.some((id) => id.endsWith("/connect-in-setup"))).toBe(false);
  });

  it("is a different site when the person changes where it runs", () => {
    const own = idsOf({ hosting: ["self-hosted"] }, [connect]);
    expect(own).toEqual(idsOf({ hosting: ["self-hosted"] }));
    expect(own).not.toContain(connect);
  });
});

describe("the chat apps for alerts", () => {
  const WITH = { glucose: ["dexcom-g7"], insulin: ["none"], hosting: ["self-hosted"] };
  const products = (chat: string[], more: Answers = {}) =>
    readAnswers({ ...WITH, chat, ...more }).selections.products;

  it("are in the order in which the person selected them", () => {
    expect(products(["whatsapp", "discord"])).toEqual(["whatsapp", "discord"]);
    expect(products(["discord", "whatsapp", "discord"])).toEqual(["discord", "whatsapp"]);
    expect(products(["not-now"])).toEqual([]);
    expect(products(["sms", "email", "toString"])).toEqual([]);
  });

  it.each([
    ["a meter, which has no alert", { glucose: ["meter"] }],
    ["a helper, because the new owner sets up the alerts", { who: ["helper"] }],
  ])("are not asked for %s", (_, more) => {
    expect(readAnswers({ ...WITH, ...more }).questions).not.toContain("chat");
    expect(products(["discord"], more)).toEqual([]);
  });

  it("need to know who runs a site that is there already, and nothing else of it", () => {
    const site = { ...WITH, start: ["nocturne"] };
    expect(readAnswers(site).questions).not.toContain("hosting");
    expect(readAnswers({ ...site, chat: ["not-now"] }).questions).not.toContain("hosting");
    const { questions, selections } = readAnswers({ ...site, chat: ["slack"] });
    expect(questions).toContain("hosting");
    expect(questions).not.toContain("server");
    expect(selections).toMatchObject({ hasSite: true, hosting: "self-hosted" });
  });
});
