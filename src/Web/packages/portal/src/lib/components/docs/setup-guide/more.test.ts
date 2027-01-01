import { CONNECTOR_SOURCES, UPLOADER_SOURCES } from "@nocturne/api-client/data-sources";
import { describe, expect, it } from "vitest";
import { misfits, planOf, readAnswers, selectedOptions } from "./answers.js";
import { matrix } from "./matrix.js";
import { pictureOf, pictureText } from "./picture.svelte.js";
import { copyFragment, readCopy, type PlanCopy } from "./plan-copy.js";
import { systemOptions } from "./plan.js";
import { MORE_SOURCES, product, type ProductId } from "./products.js";
import {
  answerElsewhere,
  DISPLAYS,
  endingService,
  MAKER_APP,
  question,
} from "./questions.svelte.js";
import type { Answers, QuestionId } from "./types.js";

const BASE: Answers = {
  who: ["self"],
  start: ["new"],
  glucose: ["dexcom-g7"],
  phone: ["iphone"],
  app: [MAKER_APP],
  insulin: ["pen"],
  people: ["nobody"],
  hosting: ["hosted"],
};
const planned = (more: Answers) => planOf(readAnswers({ ...BASE, ...more }), []);
const part = (answers: Answers) => planned(answers).chapters.find(({ id }) => id === "more-data");
const ids = (answers: Answers) =>
  planned(answers).chapters.flatMap(({ steps }) => steps.map(({ id }) => id));
const pump = (id: string, runner: string): Answers => ({
  insulin: ["pump"],
  pump: [id],
  runner: [runner],
});
/** What the page of the connector must leave off, and who brings it. */
const off = (answers: Answers, id: ProductId) =>
  part(answers)
    ?.steps.find((step) => step.product === id && step.kind === "enter-account")
    ?.leavesOff?.map(({ kind, by }) => `${kind} from ${by}`);

describe("each app and service that Nocturne can connect", () => {
  /** The ones that no question offers, and why. */
  const NOT_OFFERED: Partial<Record<ProductId, string>> = {
    mylife: "Its service ends. A search leads to Glooko.",
    rockit: "No public source says which pumps it runs, so it is offered for none.",
  };

  /** All that an answer to one of the questions sets up. */
  function reachable(): ReadonlySet<string> {
    const phones = ["iphone", "android"];
    const answers: Answers[] = [
      { start: ["nightscout"] },
      ...matrix.pumps.flatMap(({ id }) => systemOptions(id).map((option) => pump(id, option.id))),
      ...matrix.sensors.flatMap(({ id }) => [
        { glucose: [id] },
        ...question("app", readAnswers({ ...BASE, glucose: [id], phone: [] }).asker).options.map(
          (app) => ({ glucose: [id], app: [app.id] })
        ),
      ]),
      { places: Object.keys(DISPLAYS), displays: Object.values(DISPLAYS).flat() },
      ...question("more", readAnswers({}).asker).options.map(({ id }) => ({ more: [id] })),
    ];
    return new Set(
      answers
        .flatMap((each) => phones.map((phone) => ({ ...each, phone: [phone] })))
        // Without another source, each of the last question has its steps.
        .flatMap((each) => [each, { ...each, glucose: each.glucose ?? [] }])
        .flatMap((each) => planned(each).chapters.flatMap(({ steps }) => steps))
        .flatMap(({ product: id }) => id ?? [])
    );
  }

  it("is the answer to a question, or has a reason not to be one", () => {
    const offered = reachable();
    const all = [...CONNECTOR_SOURCES, ...UPLOADER_SOURCES].map(({ id }) => id as ProductId);
    expect(all.filter((id) => !offered.has(id)).sort()).toEqual(Object.keys(NOT_OFFERED).sort());
  });
});

describe("what else a person uses", () => {
  it.each([[undefined], [["nothing"]], [[]], [["aliens"]]])("adds nothing for %j", (more) => {
    const without = planned({});
    expect(planned(more ? { more } : {})).toEqual(without);
    expect(part({})).toBeUndefined();
  });

  it("only adds steps, for each pump, sensor and way to start", () => {
    for (const start of ["new", "nightscout", "nocturne", "both"]) {
      for (const device of [
        ...matrix.pumps.flatMap(({ id }) => systemOptions(id).map((option) => pump(id, option.id))),
        ...matrix.sensors.map(({ id }) => ({ glucose: [id] })),
        { glucose: ["meter"] },
        { glucose: [] },
      ]) {
        const answers = { ...device, start: [start], phone: ["android"] };
        const before = planned(answers);
        const after = planned({ ...answers, more: [...MORE_SOURCES] });
        // Google Health also needs a server that has it turned on.
        const added = ["more-data", "server"];
        const rest = after.chapters
          .filter(({ id }) => !added.includes(id))
          .map((chapter) => ({
            ...chapter,
            steps: chapter.steps.map(({ turnsOn: _, ...step }) => step),
          }));
        expect(rest).toEqual(before.chapters);
        expect(after.sources).toEqual(before.sources);
        expect(after.safeToStopAfter).toBe(before.safeToStopAfter);
      }
    }
  });

  it.each(MORE_SOURCES.filter((id) => id !== "nightscout-uploader"))(
    "has the steps of %s, which can wait until after the first reading",
    (id) => {
      const chapter = part({ more: [id] })!;
      expect(chapter.optional).toBe(true);
      expect(chapter.steps.map(({ kind }) => kind)).toEqual(product(id).steps);
      expect(chapter.needs).toEqual(product(id).needs);
    }
  );

  it("leaves off what the plan has from another source, so that no dose counts two times", () => {
    const tandem = pump("tslim-x2", "Control-IQ");
    const all = ["glucose from dexcom", "insulin from tandem", "carbs from tandem"];
    for (const id of ["tidepool", "gluroo", "nocturneremote"] as const) {
      expect(off({ ...tandem, more: [id] }, id)).toEqual(all);
      expect(off({ more: [id] }, id)).toEqual(["glucose from dexcom"]);
      expect(off({ glucose: [], more: [id] }, id)).toBeUndefined();
    }
    // What only Nightscout brings comes from there until it is off.
    for (const start of ["nightscout", "both"]) {
      for (const device of [{}, pump("equil", "by-hand"), { glucose: ["dexcom-one-plus"] }]) {
        const from = "glucose" in device ? "nightscout" : "dexcom";
        expect(off({ ...device, start: [start], more: ["gluroo"] }, "gluroo")).toEqual([
          `glucose from ${from}`,
          "insulin from nightscout",
          "carbs from nightscout",
        ]);
      }
      expect(off({ ...tandem, start: [start], more: ["gluroo"] }, "gluroo")).toEqual(all);
    }
    // The first one that a person adds brings it, and the next one leaves it off.
    const two = { more: ["tidepool", "gluroo"] };
    expect(off(two, "tidepool")).toEqual(["glucose from dexcom"]);
    expect(off(two, "gluroo")).toEqual([
      "glucose from dexcom",
      "insulin from tidepool",
      "carbs from tidepool",
    ]);
  });

  it("brings each kind from one account only after Nightscout is off", () => {
    const moving = { start: ["nightscout"], more: ["gluroo", "tidepool"] };
    const turned = (answers: Answers) =>
      planned(answers)
        .chapters.flatMap(({ steps }) => steps)
        .find(({ kind }) => kind === "turn-off-nightscout-connector")!.turnsOn;
    expect(turned(moving)).toEqual([
      { product: "tidepool", kinds: ["insulin", "carbs"], staysOff: ["glucose"] },
    ]);
    expect(turned({ ...moving, ...pump("tslim-x2", "Control-IQ") })).toBeUndefined();
    expect(turned({ start: ["nightscout"] })).toBeUndefined();
  });

  it("opens the finished step again when there is something else to leave off", () => {
    const step = (answers: Answers) =>
      part(answers)!.steps.find(
        (each) => each.product === "gluroo" && each.kind === "enter-account"
      )!.id;
    const alone = step({ more: ["gluroo"] });
    expect(step({ more: ["tidepool", "gluroo"] })).not.toBe(alone);
    expect(step({ ...pump("tslim-x2", "Control-IQ"), more: ["gluroo"] })).not.toBe(alone);
    // The last part turned these on again, so a pump that brings them later opens the step.
    const moving = { start: ["nightscout"], more: ["gluroo"] };
    expect(step({ ...moving, ...pump("tslim-x2", "Control-IQ") })).not.toBe(step(moving));
    // The first account brings the doses after Nightscout, so another one must turn them off again.
    expect(step({ ...moving, more: ["tidepool", "gluroo"] })).not.toBe(step(moving));
    // Who brings it changes nothing in Nocturne.
    expect(step({ glucose: ["libre3-plus"], more: ["gluroo"] })).toBe(alone);
  });

  it("asks which pump it is before an account that can have the same doses", () => {
    const waits = part({ insulin: ["pump"], more: ["gluroo"] })!;
    expect([waits.status, waits.asks]).toEqual(["needs-answer", ["pump"]]);
  });

  it("asks what runs the pump before an account that can have the same doses", () => {
    const open = { insulin: ["pump"], pump: ["tslim-x2"], more: ["gluroo", "myfitnesspal"] };
    const waits = part(open)!;
    expect([waits.status, waits.asks]).toEqual(["needs-answer", ["system"]]);
    expect(new Set(waits.steps.map((step) => step.product))).toEqual(new Set(["myfitnesspal"]));
    expect(part({ ...open, more: ["myfitnesspal"] })!.status).toBe("to-do");
    expect(part({ ...open, runner: ["Control-IQ"] })!.status).toBe("to-do");
  });

  it("waits while the plan still asks for the glucose", () => {
    // Tandem Source has the glucose hours late, so the plan asks for the sensor.
    const late = { ...pump("tslim-x2", "Control-IQ"), glucose: [], phone: ["android"] };
    for (const id of ["nightscout-uploader", "gluroo"]) {
      const waits = part({ ...late, more: [id] })!;
      expect([waits.status, waits.asks, waits.steps]).toEqual(["needs-answer", ["sensor"], []]);
      expect(planned({ ...late, more: [id] }).covered).toEqual(planned(late).covered);
    }
    // An app for another phone reads the sensor.
    const unfit = { phone: ["android"], app: ["zukka"], more: ["nightscout-uploader"] };
    expect(part(unfit)!.asks).toEqual(["app"]);
  });

  it("connects no second app for the glucose, and says who sends it", () => {
    const uploader = { phone: ["android"], more: ["nightscout-uploader"] };
    expect(part(uploader)).toBeUndefined();
    expect(planned(uploader).covered).toContainEqual({
      what: "nightscout-uploader",
      by: "dexcom",
    });
    const only = { ...uploader, glucose: ["dexcom-one-plus"] };
    expect(part(only)!.steps.map(({ kind }) => kind)).toEqual([
      "create-app-token",
      "enter-site-in-app",
      "check-active",
    ]);
    // An app must not move away from Nightscout before the people who look at it.
    const moving = { ...only, start: ["nightscout"] };
    expect(part(moving)).toBeUndefined();
    expect(planned(moving).covered).toContainEqual({
      what: "nightscout-uploader",
      by: "nightscout",
    });
  });

  it("has no app for another phone, and keeps it for when the phone changes back", () => {
    const uploader = { glucose: ["dexcom-one-plus"], more: ["nightscout-uploader", "oura"] };
    const options = (phone: string[]) =>
      question("more", readAnswers({ ...BASE, phone }).asker).options.map(({ id }) => id);
    expect(options(["android"])).toEqual(["nothing", ...MORE_SOURCES]);
    expect(options([])).toEqual(["nothing", ...MORE_SOURCES]);
    for (const phone of ["iphone", "none"]) {
      expect(options([phone])).toEqual(["nothing", ...MORE_SOURCES.slice(1)]);
      const answers = { ...BASE, ...uploader, phone: [phone] };
      const reading = readAnswers(answers);
      expect(misfits(reading, answers).map(({ option }) => option.id)).toEqual([
        "nightscout-uploader",
      ]);
      expect(part(answers)!.steps.every((step) => step.product === "oura")).toBe(true);
    }
  });

  it("is in the picture when the plan connects it", () => {
    const draw = (more: Answers) => {
      const answers = { ...BASE, ...more };
      const reading = readAnswers(answers);
      return pictureText(pictureOf(reading, answers, planOf(reading, [])));
    };
    expect(draw({ more: ["oura", "tidepool"] })).toContain(
      "Tidepool, then Nocturne. Oura, then Nocturne."
    );
    const covered = draw({ phone: ["android"], more: ["nightscout-uploader"] });
    expect(covered).not.toContain("Uploader");
    expect(draw({ more: ["nothing"] })).toBe(draw({}));
  });
});

describe("a search", () => {
  const asker = readAnswers(BASE).asker;

  it("finds mylife, which no question offers, and the service in its place", () => {
    for (const query of ["mylife", "MyLife Cloud", "mylife app"]) {
      expect(endingService(query)).toEqual({ name: "MyLife", instead: "Glooko" });
      for (const id of ["who", "glucose", "more"] satisfies QuestionId[]) {
        expect(answerElsewhere(id, query, asker)).toBeUndefined();
      }
    }
    expect(endingService("tidepool")).toBeUndefined();
  });

  it("finds each of these from another question", () => {
    for (const id of MORE_SOURCES) {
      const found = answerElsewhere("who", product(id).name, asker);
      expect(found).toMatchObject({ id: "more", title: product(id).name });
      expect(found?.otherPhone).toBe(id === "nightscout-uploader");
    }
  });
});

describe("a link", () => {
  it("has what else the person uses, and the steps that they finished", () => {
    const answers: Answers = { ...BASE, more: ["gluroo", "oura"] };
    const done = ids(answers);
    const copy: PlanCopy = { answers, open: [], done, aside: [], mapped: true };
    const read = readCopy(copyFragment(copy))!;
    expect(read.answers.more).toEqual(["gluroo", "oura"]);
    expect([...read.done].sort()).toEqual([...done].sort());
    expect(selectedOptions(readAnswers(read.answers), read.answers, "more")).toHaveLength(2);
  });
});
