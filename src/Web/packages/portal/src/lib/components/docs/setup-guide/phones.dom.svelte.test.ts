import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { goto } from "$app/navigation";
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
import type { QuestionId } from "./types.js";
import WelcomeBack from "./WelcomeBack.svelte";

const ask = (id: QuestionId) => show(QuestionScreen, { id });
const shown = (selector: string) => document.querySelector(selector)?.textContent ?? "";

function answer(more: Partial<Record<QuestionId, string[]>> = {}) {
  const answers = {
    who: ["self"],
    start: ["new"],
    glucose: ["libre3-plus"],
    phone: ["iphone"],
    app: ["maker-app"],
    insulin: ["pump"],
    pump: ["omnipod-dash"],
    runner: ["loop"],
    places: ["phone"],
    displays: ["loopfollow"],
    people: ["nobody"],
    hosting: ["hosted"],
    ...more,
  };
  for (const [id, options] of Object.entries(answers)) guide.answer(id as QuestionId, options);
}

beforeEach(() => {
  guide.clear();
  vi.mocked(goto).mockClear();
});
afterEach(close);

describe("a list for one phone", () => {
  it("finds an app for the other phone, and nobody can select it", async () => {
    answer({ phone: ["android"], runner: [] });
    ask("runner");
    expect(control("AndroidAPS")).toBeDefined();
    expect(control("Loop")).toBeUndefined();
    expect(shown("[data-short-list]")).toContain("only for an iPhone");

    await press("Search");
    await type("input[type=search]", "loop");
    expect(control("Loop")).toBeUndefined();
    const said = shown("[data-no-answer]");
    expect(said).toContain("Only for an iPhone: Loop.");
    expect(said).toContain("an Android phone shows the readings");
  });

  it("says it at another question too", async () => {
    answer({ phone: ["android"], runner: [] });
    ask("glucose");
    await type("input[type=search]", "trio");
    expect(shown("[data-no-answer]")).toContain("Only for an iPhone: Trio.");
  });

  it("leads to the phone, which is the one of the person who looks for the last list", async () => {
    answer({ who: ["caregiver"], viewer: ["android"], displays: [] });
    ask("displays");
    await press("Change the phone");
    answer({ phone: ["none"], runner: [] });
    ask("runner");
    expect(shown("[data-short-list]")).toContain("no phone shows the readings");
    await press("Change the phone");
    expect(opened()).toEqual(["viewer", "phone"]);
  });
});

describe("another phone", () => {
  it("names at once what does not fit, and each question says it again", async () => {
    answer();
    ask("phone");
    expect(document.querySelector("[data-asks-again]")).toBeNull();
    await press("An Android phone");
    expect(shown("[data-asks-again]")).toContain("Loop and LoopFollow");
    expect(shown("[data-asks-again]")).toContain("What runs the pump?");

    ask("runner");
    expect(shown("[data-misfit]")).toContain("Only for an iPhone: Loop.");
    expect(isOff("Continue")).toBe(true);
    await press("AndroidAPS");
    expect(document.querySelector("[data-misfit]")).toBeNull();
    expect(guide.answers.runner).toEqual(["aaps"]);
  });

  it("drops an app that does not fit when the person goes on with the others", async () => {
    answer({ displays: ["loopfollow", "sugarmate"], runner: ["by-hand"] });
    guide.answer("phone", ["android"]);
    ask("displays");
    await press("Continue");
    expect(guide.answers.displays).toEqual(["sugarmate"]);
    expect(guide.misfits).toEqual([]);
  });

  it("asks each question again after a finished plan, and keeps what was done", async () => {
    answer();
    guide.reachMap();
    for (const { steps } of guide.plan.chapters) for (const step of steps) guide.finish(step);
    const done = [...guide.done];
    expect(guide.complete).toBe(true);

    ask("phone");
    await press("An Android phone");
    expect(guide.misfits).toEqual([]);
    await press("Save this answer");
    expect(opened()).toEqual(["runner"]);
    expect(guide.complete).toBe(false);
    ask("runner");
    await press("Leave it open");
    expect(opened().at(-1)).toBe("displays");
    expect(guide.done).toEqual(done);

    guide.answer("phone", ["iphone"]);
    guide.answer("runner", ["loop"]);
    expect(guide.complete).toBe(true);
  });

  it("can wait, and then the apps stay named", async () => {
    answer({ app: ["zukka"], displays: ["loopfollow", "sugarmate"] });
    guide.reachMap();
    guide.answer("phone", ["android"]);
    const before = JSON.stringify(guide.answers);
    for (const id of ["app", "displays"] as const) {
      ask(id);
      await press("Decide later");
      expect(opened().at(-1)).toBe("map");
    }
    expect(JSON.stringify(guide.answers)).toBe(before);
  });
});

describe("a plan with an app for another phone", () => {
  beforeEach(() => {
    answer();
    guide.reachMap();
    guide.answer("phone", ["android"]);
  });

  it("asks first, in place of the next part", async () => {
    show(PlanMap, {});
    const said = shown("[data-misfit]");
    expect(said).toContain("Only for an iPhone: Loop and LoopFollow.");
    expect(document.querySelector("#map-next")).toBeNull();
    await press("What runs the pump?");
    await press("Change the phone");
    expect(opened()).toEqual(["runner", "phone"]);
  });

  it("says it on a new visit and on paper", async () => {
    show(WelcomeBack, {});
    expect(text()).toContain("do not fit the phone");
    await press("Continue");
    expect(opened()).toEqual(["runner"]);
    show(OnePage, {});
    expect(shown("[data-misfit]")).toContain("Loop and LoopFollow");
  });
});

describe("the phone of a person who looks", () => {
  it("is asked after a new place in a finished plan, and then what to use there", () => {
    answer({ who: ["caregiver"], places: ["bed"], displays: ["clock"] });
    guide.reachMap();
    guide.answer("places", ["bed", "phone"]);
    expect(guide.after("places")).toBe("viewer");
    guide.answer("viewer", ["android"]);
    expect(guide.after("viewer")).toBe("displays");
    guide.answer("displays", ["clock", "prelude"]);
    guide.answer("viewer", ["android"]);
    expect(guide.after("viewer")).toBeNull();
    guide.answer("viewer", ["iphone"]);
    expect(guide.after("viewer")).toBe("displays");
  });

  it("is an open question in a plan from before it, which stays complete", () => {
    answer({ who: ["caregiver"], viewer: ["iphone"] });
    guide.reachMap();
    for (const { steps } of guide.plan.chapters) for (const step of steps) guide.finish(step);
    const { viewer: _, ...answers } = guide.answers;
    const done = [...guide.done];
    guide.adopt({ answers, open: [], done, aside: [], mapped: true });
    expect(guide.open).toEqual(["viewer"]);
    expect(guide.misfits).toEqual([]);
    expect(guide.complete).toBe(true);
    expect(guide.done).toEqual(done);
  });
});
