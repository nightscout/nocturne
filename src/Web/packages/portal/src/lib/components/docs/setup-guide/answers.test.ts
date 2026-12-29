import { describe, expect, it } from "vitest";
import { planOf, readAnswers, selectedOptions } from "./answers.js";
import { matrix } from "./matrix.js";
import { PRODUCTS } from "./products.js";
import { DISPLAYS, PEOPLE, PLACE_IDS, question } from "./questions.svelte.js";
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

  it("never waits for a sensor that a person does not have", () => {
    for (const start of ["new", "nightscout", "nocturne", "both"]) {
      const plan = planOf(reading({ start: [start], glucose: ["meter"], insulin: ["pen"] }), []);
      expect(plan.safeToStopAfter).toBe("first-reading");
      expect(plan.chapters.flatMap(({ asks }) => asks)).toEqual([]);
      expect(plan.chapters.filter(({ status }) => status !== "to-do")).toEqual([]);
    }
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

  it("is a different site when the person changes where it runs", () => {
    const own = idsOf({ hosting: ["self-hosted"] }, [connect]);
    expect(own).toEqual(idsOf({ hosting: ["self-hosted"] }));
    expect(own).not.toContain(connect);
  });
});
