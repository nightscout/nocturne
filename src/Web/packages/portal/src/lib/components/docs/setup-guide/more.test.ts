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

  const TANDEM = pump("tslim-x2", "Control-IQ");
  const leftOut = (answers: Answers) => planned(answers).leftOut;
  const last = (answers: Answers) =>
    planned(answers).chapters.find(({ id }) => id === "turn-off-nightscout")!.steps;

  it("leaves off what the plan has from another source, so that no dose counts two times", () => {
    const all = ["glucose from dexcom", "insulin from tandem", "carbs from tandem"];
    for (const id of ["tidepool", "nocturneremote"] as const) {
      expect(off({ ...TANDEM, more: [id] }, id)).toEqual(all);
      expect(off({ more: [id] }, id)).toEqual(["glucose from dexcom"]);
      expect(off({ glucose: [], more: [id] }, id)).toBeUndefined();
      // What only Nightscout brings comes from there until it is off.
      for (const start of ["nightscout", "both"]) {
        for (const device of [{}, pump("equil", "by-hand"), { glucose: ["dexcom-one-plus"] }]) {
          const from = "glucose" in device ? "nightscout" : "dexcom";
          expect(off({ ...device, start: [start], more: [id] }, id)).toEqual([
            `glucose from ${from}`,
            "insulin from nightscout",
            "carbs from nightscout",
          ]);
        }
        expect(off({ ...TANDEM, start: [start], more: [id] }, id)).toEqual(all);
      }
    }
  });

  it("has the account that sends more first, and the next one leaves off the same", () => {
    const two = { more: ["tidepool", "gluroo"] };
    expect(off(two, "gluroo")).toEqual(["glucose from dexcom"]);
    expect(off(two, "tidepool")).toEqual([
      "glucose from dexcom",
      "insulin from gluroo",
      "carbs from gluroo",
    ]);
    const other = { more: ["tidepool", "nocturneremote"] };
    expect(off(other, "nocturneremote")).toEqual(["glucose from dexcom"]);
    expect(off(other, "tidepool")).toContain("insulin from nocturneremote");
  });

  it("connects Gluroo for the glucose only, or not at all, beside another source of the doses", () => {
    expect(off({ more: ["gluroo"] }, "gluroo")).toEqual(["glucose from dexcom"]);
    expect(off({ glucose: [], more: ["gluroo"] }, "gluroo")).toBeUndefined();
    const onlyGlucose = { ...TANDEM, glucose: ["dexcom-one-plus"], more: ["gluroo"] };
    expect(off(onlyGlucose, "gluroo")).toEqual(["insulin from tandem", "carbs from tandem"]);
    expect(leftOut(onlyGlucose)).toEqual([]);

    const covered = { ...TANDEM, more: ["gluroo"] };
    expect(part(covered)).toBeUndefined();
    expect(leftOut(covered)).toEqual([
      { what: "gluroo", by: ["dexcom", "tandem"], doses: "tandem", later: false },
    ]);
    expect(leftOut({ more: ["gluroo", "nocturneremote"] })).toEqual([
      {
        what: "gluroo",
        by: ["dexcom", "nocturneremote"],
        doses: "nocturneremote",
        later: false,
      },
    ]);
  });

  it("connects Gluroo after Nightscout is off", () => {
    const moving = { start: ["nightscout"], more: ["gluroo"] };
    expect(part(moving)).toBeUndefined();
    expect(leftOut(moving)).toEqual([
      { what: "gluroo", by: ["dexcom", "nightscout"], doses: "nightscout", later: true },
    ]);
    const kinds = last(moving).map(({ kind }) => kind);
    const at = kinds.indexOf("turn-off-nightscout-connector");
    expect(kinds.slice(at + 1, at + 5)).toEqual(product("gluroo").steps);
    const account = last(moving).find(({ kind }) => kind === "enter-account")!;
    expect(account.leavesOff).toEqual([{ kind: "glucose", by: "dexcom" }]);
    // The step is another one than for a person who never had Nightscout.
    expect(ids({ more: ["gluroo"] })).not.toContain(account.id);

    // Nightscout stays on for these, so Gluroo has no place.
    for (const answers of [
      { ...moving, ...pump("equil", "by-hand") },
      { ...moving, glucose: ["dexcom-one-plus"] },
    ]) {
      expect(last(answers)).toEqual([]);
      expect(leftOut(answers)).toMatchObject([{ what: "gluroo", later: false }]);
    }
    // Another source has the doses after Nightscout.
    for (const more of [{ ...TANDEM }, { more: ["gluroo", "nocturneremote"] }]) {
      expect(last({ ...moving, ...more }).some((step) => step.product === "gluroo")).toBe(false);
      expect(leftOut({ ...moving, ...more })).toMatchObject([{ what: "gluroo", later: false }]);
    }
  });

  it("brings each kind from one account only after Nightscout is off", () => {
    const turned = (answers: Answers) =>
      last(answers).find(({ kind }) => kind === "turn-off-nightscout-connector")!.turnsOn;
    const moving = { start: ["nightscout"], more: ["nocturneremote", "tidepool"] };
    const takesOver = { kinds: ["insulin", "carbs"], staysOff: ["glucose"] };
    expect(turned(moving)).toEqual([{ product: "nocturneremote", ...takesOver }]);
    expect(turned({ ...moving, more: ["tidepool"] })).toEqual([
      { product: "tidepool", ...takesOver },
    ]);
    // Gluroo takes over, with steps of its own.
    expect(turned({ ...moving, more: ["tidepool", "gluroo"] })).toBeUndefined();
    expect(turned({ ...moving, ...TANDEM })).toBeUndefined();
    expect(turned({ start: ["nightscout"] })).toBeUndefined();
  });

  it("opens the finished step again when there is something else to leave off", () => {
    const step = (answers: Answers) =>
      part(answers)!.steps.find(
        (each) => each.product === "tidepool" && each.kind === "enter-account"
      )!.id;
    const alone = step({ more: ["tidepool"] });
    expect(step({ more: ["tidepool", "gluroo"] })).not.toBe(alone);
    expect(step({ ...TANDEM, more: ["tidepool"] })).not.toBe(alone);
    // The last part turned these on again, so a pump that brings them later opens the step.
    const moving = { start: ["nightscout"], more: ["tidepool"] };
    expect(step({ ...moving, ...TANDEM })).not.toBe(step(moving));
    // The first account brings the doses after Nightscout, so another one must turn them off again.
    for (const more of [
      ["tidepool", "gluroo"],
      ["tidepool", "nocturneremote"],
    ]) {
      expect(step({ ...moving, more })).not.toBe(step(moving));
    }
    // Who brings it changes nothing in Nocturne.
    expect(step({ glucose: ["libre3-plus"], more: ["tidepool"] })).toBe(alone);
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
    const moving = { ...BASE, start: ["nightscout"], more: ["gluroo"] };
    const reading = readAnswers(moving);
    expect(pictureOf(reading, moving, planOf(reading, [])).sends).toContainEqual(
      expect.objectContaining({ id: "gluroo", detail: "After Nightscout is off" })
    );
    expect(draw({ ...pump("tslim-x2", "Control-IQ"), more: ["gluroo"] })).not.toContain("Gluroo");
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
