import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { tick } from "svelte";
import { goto } from "$app/navigation";
import { page } from "$app/state";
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
import ChapterDone from "./ChapterDone.svelte";
import { guide } from "./guide.svelte.js";
import OnePage from "./OnePage.svelte";
import PlanMap from "./PlanMap.svelte";
import QuestionScreen from "./QuestionScreen.svelte";
import { questionText } from "./question-text.svelte.js";
import SetupGuide from "./SetupGuide.svelte";
import StepScreen from "./StepScreen.svelte";
import { chapterTitle, keepRunnerText } from "./text.svelte.js";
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
    more: ["nothing"],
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
    expect(shown("[data-phone-note]")).toContain("no iPhone apps");

    await press("Search");
    await type("input[type=search]", "loop");
    expect(control("Loop")).toBeUndefined();
    const said = shown("[data-no-answer]");
    expect(said).toContain("Loop is only for an iPhone.");
    expect(said).toContain("An Android phone shows the readings");
  });

  it("says it at another question too", async () => {
    answer({ phone: ["android"], runner: [] });
    ask("glucose");
    await type("input[type=search]", "trio");
    expect(shown("[data-no-answer]")).toContain("Trio is only for an iPhone.");
  });

  it("leads to the phone, which is the one of the person who looks for the last list", async () => {
    answer({ who: ["caregiver"], viewer: ["android"], displays: [] });
    ask("displays");
    await press("Change this answer");
    answer({ phone: ["none"], runner: [] });
    ask("runner");
    expect(shown("[data-phone-note]")).toContain("No phone shows the readings");
    await press("Change this answer");
    expect(opened()).toEqual(["viewer", "phone"]);
  });
});

describe("a search that finds apps for both phones", () => {
  it("has the one that fits first, and says both", async () => {
    answer({ phone: ["android"], app: [] });
    ask("app");
    await press("Search");
    await type("input[type=search]", "xdrip");
    const said = shown("[data-no-answer]").replace(/\s+/g, " ");
    expect(said).toMatch(/In the list: xDrip\+\..*xDrip4iOS and Zukka are only for an iPhone\./);
    const fits = control("xDrip+")!;
    const note = document.querySelector("[data-phone-note]")!;
    expect(fits.compareDocumentPosition(note) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
  });
});

describe("another phone", () => {
  it("names at once what does not fit, and each question says it again", async () => {
    answer();
    ask("phone");
    expect(document.querySelector("[data-asks-again]")).toBeNull();
    await press("An Android phone");
    expect(shown("[data-asks-again]")).toContain("Loop and LoopFollow");

    ask("runner");
    expect(shown("[data-misfit]")).toContain("Loop is only for an iPhone.");
    expect(isOff("Continue")).toBe(true);
    await press("AndroidAPS");
    expect(document.querySelector("[data-misfit]")).toBeNull();
    expect(guide.answers.runner).toEqual(["aaps"]);
  });

  it("keeps the note until the person goes on", async () => {
    answer({ runner: ["by-hand"] });
    guide.answer("phone", ["android"]);
    ask("displays");
    await press("Prelude");
    expect(shown("[data-misfit]")).toContain("LoopFollow");
    await press("Continue");
    expect(guide.answers.displays).toEqual(["prelude"]);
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
    await press("Decide later");
    expect(opened().at(-1)).toBe("map");
    expect(guide.done).toEqual(done);

    guide.answer("phone", ["iphone"]);
    expect(guide.complete).toBe(true);
  });

  it("can wait, and then the apps stay named", async () => {
    answer({ app: ["zukka"], displays: ["loopfollow", "sugarmate"] });
    guide.reachMap();
    guide.answer("phone", ["android"]);
    const before = JSON.stringify(guide.answers);
    for (const id of ["app", "runner", "displays"] as const) {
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
    expect(said).toContain("Loop and LoopFollow are only for an iPhone.");
    expect(document.querySelector("#map-next")).toBeNull();
    await press("Check your answers");
    await press("Change this answer");
    expect(opened()).toEqual(["runner", "phone"]);
  });

  it("says it on a new visit and on paper", async () => {
    show(WelcomeBack, {});
    expect(text()).toContain("Loop and LoopFollow are only for an iPhone.");
    await press("Continue");
    expect(opened()).toEqual(["runner"]);
    show(OnePage, {});
    expect(shown("[data-misfit]")).toContain("Loop and LoopFollow");
  });
});

describe("the parts of a plan with an app for another phone", () => {
  const parts = () => document.body.textContent!;

  it("are all on the map, and the ones that need the app wait for it", () => {
    answer({ app: ["zukka"], runner: ["by-hand"] });
    guide.reachMap();
    guide.answer("phone", ["android"]);
    show(PlanMap, {});
    for (const { id } of guide.plan.chapters) expect(parts(), id).toContain(chapterTitle(id));
    expect(guide.plan.chapters[0].asks).toEqual(["app"]);
    // No other app takes the place of Zukka.
    const products = guide.plan.chapters.flatMap(({ steps }) => steps.map((s) => s.product));
    expect(products).not.toContain("librelinkup");
    expect(products).not.toContain("zukka");
  });

  it("go on when only a way to look at the glucose does not fit", () => {
    answer({ runner: ["by-hand"] });
    guide.reachMap();
    guide.answer("phone", ["android"]);
    expect(guide.misfits.map(({ question }) => question)).toEqual(["displays"]);
    expect(guide.next?.id).toBe("get-ready");
    expect(guide.next?.asks).toEqual([]);
    show(PlanMap, {});
    expect(parts()).toContain(chapterTitle("get-ready"));
  });

  it("do not wait for the app of the sensor when another app brings the glucose", () => {
    answer({ phone: ["android"], app: ["zukka"], runner: ["aaps"], displays: [] });
    guide.reachMap();
    expect(guide.misfits.map(({ option }) => option.id)).toEqual(["zukka"]);
    expect(guide.plan.chapters.flatMap(({ asks }) => asks)).toEqual([]);
  });

  it("say nothing about a missing way, also in a plan without a phone", () => {
    for (const app of ["no-app", "not-sure"]) {
      answer({ phone: ["none"], app: [app], displays: [] });
      guide.reachMap();
      expect(guide.misfits.map(({ option }) => option.id)).toEqual(["loop"]);
      expect(guide.unreadable).toBeUndefined();
      expect(guide.asksForApp).toBe(false);
      guide.clear();
    }
  });

  it("have one first question when the app of the sensor does not fit either", () => {
    answer({ phone: ["none"], app: ["zukka"], runner: ["by-hand"], displays: [] });
    guide.reachMap();
    expect(guide.misfits.map(({ option }) => option.id)).toEqual(["zukka"]);
    expect(guide.asksForApp).toBe(false);
  });

  it("go from a new server to its site, also when an app does not fit", async () => {
    answer({ phone: ["android"], hosting: ["self-hosted"], server: ["linux"] });
    guide.reachMap();
    const steps = guide.plan.chapters[0].steps;
    for (const step of steps.slice(0, -1)) guide.finish(step);
    show(StepScreen, { place: guide.find(steps.at(-1)!.id)!, stuck: false });
    await press("I see this");
    expect(opened().at(-1)).toBe("step/self-hosted/open-site");
  });

  it("open the question when each step is done", async () => {
    answer({ phone: ["android"], hosting: ["self-hosted"], server: ["linux"], displays: [] });
    guide.reachMap();
    for (const step of guide.plan.chapters[0].steps) guide.finish(step);
    show(PlanMap, {});
    await press(chapterTitle("get-ready"));
    expect(opened().at(-1)).toBe("runner");
  });

  it("are not called left for later when they wait for an app", () => {
    answer();
    guide.reachMap();
    for (const { steps } of guide.plan.chapters) for (const step of steps) guide.finish(step);
    guide.answer("phone", ["android"]);
    guide.answer("runner", ["by-hand"]);
    for (const { steps } of guide.plan.chapters) for (const step of steps) guide.finish(step);
    expect(guide.misfits).toHaveLength(1);
    show(ChapterDone, { chapter: guide.plan.chapters.find(({ id }) => id === "alerts")! });
    expect(text()).not.toContain("left for later");
  });

  it("have the open question one time", () => {
    answer();
    guide.reachMap();
    guide.answer("phone", ["android"]);
    show(PlanMap, {});
    expect(document.querySelector("#map-open")).toBeNull();
  });

  it("lead a step of such an app to the map, and not to a step of another app", async () => {
    answer({ app: ["zukka"], runner: ["by-hand"] });
    guide.reachMap();
    guide.start();
    const step = guide.plan.chapters[0].steps[0].id;
    guide.answer("phone", ["android"]);
    page.url = new URL(`https://getnocturne.dev/docs/setup-guide#step/${step}`);
    show(SetupGuide, {});
    await tick();
    expect(opened().at(-1)).toBe("map");
  });
});

describe("the way back from the question about the phone", () => {
  it("goes to the question that led there, and not through the answered ones", async () => {
    answer({ runner: [] });
    guide.answer("phone", ["android"]);
    ask("runner");
    await press("Change this answer");
    ask("phone");
    await press("An iPhone");
    await press("Continue");
    expect(opened()).toEqual(["phone", "runner"]);
    // The next time, the questions have their order.
    ask("phone");
    await press("Continue");
    expect(opened().at(-1)).toBe("app");
  });
});

describe("the phone of a person who looks", () => {
  it("is the one of the new owner when a helper sets it up", () => {
    answer({ who: ["helper"], viewer: ["android"], runner: ["by-hand"] });
    ask("viewer");
    expect(text()).toContain("that person");
    ask("displays");
    expect(shown("[data-misfit]")).toContain(
      "That person will see the glucose on an Android phone."
    );
  });

  it("can be left open also in a finished plan", async () => {
    answer({ who: ["caregiver"], viewer: ["android"] });
    guide.reachMap();
    ask("viewer");
    await press("I'm not sure");
    await press("Continue without an answer");
    expect(guide.answers.viewer).toBeUndefined();
    expect(guide.misfits).toEqual([]);
  });

  it("is named before the person who looks changes", async () => {
    answer({ who: ["caregiver"], viewer: ["android"], displays: ["nightwatch"] });
    guide.reachMap();
    ask("who");
    await press("Me");
    expect(shown("[data-asks-again]")).toContain("Nightwatch is only for an Android phone.");
  });

  it("is in the text of a question to other people", () => {
    answer({ who: ["caregiver"], viewer: ["android"], displays: ["nightwatch"] });
    const [chapter] = guide.plan.chapters;
    expect(questionText(guide, chapter, chapter.steps[0], [])).toContain(
      "Phone to see the glucose: An Android phone"
    );
  });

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

describe("the words about what runs the pump", () => {
  const places: [string, () => void][] = [
    ["the card on the plan", () => show(PlanMap, {})],
    ["the note on the question", () => ask("runner")],
    ["the welcome back page", () => show(WelcomeBack, {})],
    ["the printed page", () => show(OnePage, {})],
  ];
  const planned = (more: Partial<Record<QuestionId, string[]>>, phone: string) => {
    answer(more);
    guide.reachMap();
    guide.answer("phone", [phone]);
  };
  const count = () => text().split(keepRunnerText()).length - 1;

  it("are the ones that the guide must say", () => {
    expect(keepRunnerText()).toBe(
      "Select what runs the pump now. Do not change what runs the pump because of this guide. Talk to the care team first."
    );
  });

  it.each(places)("are one time in %s, for Loop and an Android phone", (_, open) => {
    planned({}, "android");
    open();
    expect(count()).toBe(1);
  });

  it.each(places)("are one time in %s, without a phone", (_, open) => {
    planned({ displays: [] }, "none");
    expect(guide.question("runner").options.map(({ id }) => id)).toEqual(["by-hand"]);
    open();
    expect(count()).toBe(1);
  });

  it("are in no place when only an app to look at the glucose does not fit", () => {
    planned({ runner: ["by-hand"] }, "android");
    expect(guide.misfits.map(({ option }) => option.id)).toEqual(["loopfollow"]);
    for (const [name, open] of [...places, ["displays", () => ask("displays")] as const]) {
      open();
      expect(text(), name).not.toMatch(/runs the pump now|because of this guide|care team first/);
    }
  });

  it("stay while a person searches for the app, and describe the answers", async () => {
    planned({}, "android");
    ask("runner");
    await press("Search");
    await type("input[type=search]", "loop");
    expect(document.querySelector("[data-misfit]")).toBeNull();
    expect(count()).toBe(1);
    await type("input[type=search]", "");
    const group = document.querySelector("[role=radiogroup]")!;
    const described = group
      .getAttribute("aria-describedby")!
      .split(" ")
      .map((id) => document.getElementById(id)!.textContent)
      .join(" ");
    expect(described).toContain("Loop is only for an iPhone.");
    expect(described).toContain(keepRunnerText());
  });

  it("never ask for another app on the plan, and name one app as one", () => {
    planned({ displays: [] }, "android");
    show(PlanMap, {});
    expect(control("Check your answers")).toBeDefined();
    expect(text()).not.toMatch(/Select (another|other) app/);
    expect(document.querySelector("#map-misfit")!.textContent).toBe(
      "The app and the phone do not match"
    );
    guide.answer("displays", ["loopfollow"]);
    show(PlanMap, {});
    expect(document.querySelector("#map-misfit")!.textContent).toBe(
      "The apps and the phone do not match"
    );
  });

  it("say which answer each link changes when there are two", async () => {
    planned({ who: ["caregiver"], viewer: ["android"] }, "android");
    show(PlanMap, {});
    expect(control("Change this answer")).toBeUndefined();
    await press("Change the answer about the phone that shows the readings");
    await press("Change the answer about your own phone");
    expect(opened()).toEqual(["phone", "viewer"]);
  });
});
