import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { flushSync } from "svelte";
import { globSync, readFileSync } from "node:fs";
import { CONNECTOR_SOURCES } from "@nocturne/api-client/data-sources";
import { goto } from "$app/navigation";
import { docsSite } from "#lib/components/docs/site/site.svelte.js";
import { close, control, opened, press, show, text, type } from "#lib/test-stubs/guide-screen.js";
import { guide } from "./guide.svelte.js";
import { planOf, readAnswers } from "./answers.js";
import { matrix } from "./matrix.js";
import { systemOptions } from "./plan.js";
import ChapterDone from "./ChapterDone.svelte";
import OnePage from "./OnePage.svelte";
import { copyFragment, readCopy } from "./plan-copy.js";
import PlanMap from "./PlanMap.svelte";
import { MORE_SOURCES, ONE_BATCH, product, type ProductId } from "./products.js";
import { NO_APP } from "./questions.svelte.js";
import QuestionScreen from "./QuestionScreen.svelte";
import StepScreen from "./StepScreen.svelte";
import { endingOf } from "./ending.svelte.js";
import { chapterWait, keepsOn, leftOutText, stepText, syncSwitches } from "./steps.svelte.js";
import type { Answers, QuestionId } from "./types.js";

const ANSWERS: Answers = {
  who: ["self"],
  start: ["new"],
  glucose: ["dexcom-g7"],
  phone: ["iphone"],
  app: ["maker-app"],
  insulin: ["none"],
  places: ["bed"],
  displays: ["clock"],
  people: ["nobody"],
  hosting: ["hosted"],
};
const answer = (more: Answers = {}) => {
  for (const [id, options] of Object.entries({ ...ANSWERS, ...more })) {
    guide.answer(id as QuestionId, options);
  }
};
const ask = () => show(QuestionScreen, { id: "more" as QuestionId });
const steps = () => guide.plan.chapters.flatMap(({ steps }) => steps.map(({ id }) => id));
const showStep = (id: string) => show(StepScreen, { place: guide.find(id)!, stuck: false });
const finishAll = () => {
  for (const { steps } of guide.plan.chapters) for (const step of steps) guide.finish(step);
};

beforeEach(() => {
  guide.clear();
  vi.mocked(goto).mockClear();
});
afterEach(close);

describe("the question about what else a person uses", () => {
  it("comes near the end, and is easy to leave without an answer", async () => {
    answer();
    const before = steps();
    expect(guide.after("people")).toBe("more");
    expect(guide.after("more")).toBe("hosting");
    for (const leave of ["Skip", "Nothing else"]) {
      ask();
      await press(leave);
      if (leave !== "Skip") await press("Continue");
      expect(opened().at(-1)).toBe("hosting");
      expect(steps()).toEqual(before);
    }
  });

  it("has Nothing else first, which clears the others", async () => {
    answer({ phone: ["android"] });
    ask();
    const names = [...document.querySelectorAll("label")].map((card) => card.textContent!.trim());
    expect(names[0]).toMatch(/^Nothing else/);
    expect(names).toHaveLength(MORE_SOURCES.length + 1);
    await press("Oura");
    await press("Tidepool");
    expect(guide.answers.more).toEqual(["oura", "tidepool"]);
    await press("Nothing else");
    expect(guide.answers.more).toEqual(["nothing"]);
    await press("Gluroo");
    expect(guide.answers.more).toEqual(["gluroo"]);
  });

  it("leads a person who searches for mylife to Glooko, here and elsewhere", async () => {
    answer();
    for (const id of ["more", "glucose"] satisfies QuestionId[]) {
      show(QuestionScreen, { id });
      if (!document.querySelector("input[type=search]")) await press("Search");
      await type("input[type=search]", "mylife");
      expect(document.querySelector("[data-no-answer]")!.textContent).toContain("Glooko");
      expect(text()).not.toMatch(/20\d\d/);
    }
  });

  it("finds the app for another phone, and does not let a person select it", async () => {
    answer();
    ask();
    expect(text()).toContain("This list has no Android apps.");
    await type("input[type=search]", "uploader");
    expect(document.querySelectorAll("label")).toHaveLength(0);
    expect(text()).toContain("Nightscout Uploader is only for an Android phone.");
  });

  it("asks a person with a site who runs it, only for what a server must have", async () => {
    answer({ start: ["nocturne"], more: ["oura"] });
    expect(guide.questions).not.toContain("hosting");
    guide.answer("more", ["googlehealth"]);
    expect(guide.questions).toContain("hosting");
    guide.reachMap();
    guide.answer("hosting", []);
    show(QuestionScreen, { id: "hosting" as QuestionId });
    expect(text()).toContain("Google Health works only if");
    expect(text()).not.toContain("bot");
    expect(text()).not.toContain("Set up alerts");
    await press("It runs on my own server");
    await press("Save this answer");
    expect(opened().at(-1)).toBe("map");
    expect(steps()).toContain("googlehealth/set-up-on-server");
  });
});

describe("a finished plan from before the question", () => {
  it("stays complete, with the question open", () => {
    answer();
    guide.reachMap();
    finishAll();
    const { answers } = guide;
    const done = [...guide.done];
    guide.adopt({ answers, open: [], done, aside: [], mapped: true });
    expect(guide.open).toEqual(["more"]);
    expect(guide.complete).toBe(true);
    expect(guide.done).toEqual(done);
    // Another changed answer does not lead to it.
    expect(guide.after("places")).toBeNull();
  });

  it("opens from a link of then, with every finished step", () => {
    // Made with the guide of commit 3f860e5173: Dexcom G7 and t:slim X2, all done.
    const old =
      "#copy=plan&who=self&start=new&glucose=dexcom-g7&phone=iphone&app=maker-app&insulin=pump&pump=tslim-x2&runner=Control-IQ&places=bed&displays=clock&people=family&hosting=hosted&done=a0u2y8.09sbg4.c6itzc.32sne9.hiwedz.93tucd.6zqes5.7ofxp3.ee8hu0.el0bji.fwcdir.503k2e.5ql5mx.ek9nyd&end=3kx3f9";
    guide.adopt(readCopy(old)!);
    expect(guide.done).toHaveLength(14);
    expect(guide.open).toEqual(["more"]);
    expect(guide.complete).toBe(true);
    const before = [...guide.done];
    guide.answer("more", ["myfitnesspal"]);
    expect(guide.done).toEqual(before);
    expect(guide.next?.id).toBe("more-data");
  });
});

describe("the steps", () => {
  const body = () => document.querySelector("main, body")!.textContent!.replace(/\s+/g, " ");

  const TANDEM: Answers = { insulin: ["pump"], pump: ["tslim-x2"], runner: ["Control-IQ"] };

  it("say what to turn off, and where that data comes from", () => {
    answer(TANDEM);
    guide.answer("more", ["nocturneremote"]);
    showStep("nocturneremote/enter-account/glucose+insulin+carbs");
    expect(body()).toContain(
      "leave only “Sync manual BG”, “Sync notes”, “Sync activity”, “Sync food”, “Sync heart rate”, and “Sync sleep” on. Turn off all the"
    );
    expect(body()).toContain("Dexcom and Tandem Source");
    expect(body()).toContain("a dose or a meal can count two times");
    expect(body()).toContain("“Sync device status” has the status of the pump.");
    expect(body()).not.toContain("does not send therapy settings");
    guide.answer("more", ["tidepool"]);
    showStep("tidepool/enter-account/glucose+insulin+carbs");
    expect(body()).toContain("leave only “Sync manual BG” on.");
    expect(body()).not.toContain("therapy settings");
  });

  it("leave only the glucose of Gluroo on, and say what then does not come", () => {
    answer({ ...TANDEM, glucose: ["dexcom-one-plus"], more: ["gluroo"] });
    showStep("gluroo/enter-account/insulin+carbs");
    expect(body()).toContain("leave only “Sync glucose” on. Turn off all the other switches");
    expect(body()).toContain("and no insulin, carbs, meter values or notes.");
    // “All the other switches” says it.
    expect(body()).not.toContain("Sync profiles");
    show(OnePage, {});
    expect(text()).toContain("leave only “Sync glucose” on.");
    expect(text()).toContain("and no insulin, carbs, meter values or notes.");
  });

  it("have the therapy settings of the account that brings the insulin", () => {
    answer({ more: ["gluroo"] });
    showStep("gluroo/enter-account/glucose");
    expect(body()).toContain("turn off “Sync glucose”. This data comes from Dexcom.");
    expect(body()).toContain("all the other “Sync” switches are on");
    expect(body()).toContain("Then turn “Sync profiles” off too.");
    expect(body()).not.toContain("count two times");
    // CareLink has the doses, and no therapy settings.
    answer({
      insulin: ["pump"],
      pump: ["minimed-780g"],
      runner: ["SmartGuard"],
      more: ["nocturneremote"],
    });
    showStep("nocturneremote/enter-account/glucose+insulin+carbs");
    expect(body()).toContain("does not send therapy settings, so enter them in Nocturne.");
    expect(body()).not.toContain("Then turn “Sync profiles” off too.");
  });

  it("say when to turn the switches on again after Nightscout", () => {
    const LATER = "/enter-account/glucose+insulin-nightscout+carbs-nightscout";
    answer({ start: ["nightscout"], more: ["nocturneremote"] });
    showStep(`nocturneremote${LATER}`);
    expect(body()).toContain("what to turn on again");
    expect(body()).toContain("If Nightscout does not have this data, do not expect it");
    expect(body()).toContain(
      "is off already, turn off only “Sync glucose”, and leave all the others on."
    );
    showStep("nightscout/turn-off-nightscout-connector");
    expect(body()).toContain(
      "open Nocturne Remote in Nocturne. Turn on all the switches that start with “Sync”, but leave “Sync glucose” off."
    );
    expect(body()).toContain("look at the therapy settings in Nocturne");
    show(OnePage, {});
    expect(text()).toContain("but leave “Sync glucose” off.");
    expect(text()).toContain("look at the therapy settings in Nocturne");

    guide.answer("more", ["tidepool"]);
    showStep("nightscout/turn-off-nightscout-connector");
    expect(body()).toContain("Tidepool does not send therapy settings. When they change");
    // Nothing else has the glucose, and the second account leaves off what the first one has.
    guide.answer("glucose", ["dexcom-one-plus"]);
    guide.answer("more", ["nocturneremote", "tidepool"]);
    showStep("nocturneremote/enter-account/glucose-nightscout+insulin-nightscout+carbs-nightscout");
    expect(body()).toContain("is off already, leave all the switches that start with “Sync” on.");
    showStep("tidepool/enter-account/glucose+insulin+carbs");
    expect(body()).not.toContain("is off already");
  });

  it("connect Gluroo after Nightscout is off, and say so before that", () => {
    answer({ start: ["nightscout"], more: ["gluroo"] });
    const wait = "Connect Gluroo only after the step “Turn the Nightscout connection off”.";
    for (const page of [PlanMap, OnePage]) {
      show(page, {});
      expect(document.querySelector("[data-left-off]")!.textContent).toContain(wait);
    }
    showStep("nightscout/turn-off-nightscout-connector");
    expect(body()).not.toContain("open Gluroo in Nocturne. Turn on");
    expect(body()).toContain("Until Gluroo is on, Nocturne gets no insulin and no carbs.");
    showStep("gluroo+nightscout/enter-account/glucose");
    expect(body()).toContain("turn off “Sync glucose”");
  });

  it("say on the plan and on paper that Gluroo is not necessary", () => {
    answer(TANDEM);
    guide.answer("more", ["gluroo", "googlehealth"]);
    for (const page of [PlanMap, OnePage]) {
      show(page, {});
      const note = document.querySelector("[data-left-off]")!.textContent!;
      expect(note).toContain(
        "Dexcom and Tandem Source send the glucose, the insulin and the carbs."
      );
      expect(note).toContain("Do not connect Gluroo.");
      expect(note).toContain("The meter values and the notes of Gluroo then do not come");
      expect(note).toContain("turn it off before you connect Tandem Source. With both on,");
      expect(note).not.toContain("therapy settings");
    }
    expect(text()).toContain("leave “Count meals as carbs” off");
    expect(steps().filter((id) => id.startsWith("gluroo"))).toEqual([]);
  });

  const card = () => document.querySelector("[data-still-on]");
  const notes = () => document.querySelectorAll("[data-left-off]").length;
  const SMART_GUARD: Answers = {
    insulin: ["pump"],
    pump: ["minimed-780g"],
    runner: ["SmartGuard"],
  };

  it("say who has no therapy settings when Gluroo is not necessary", () => {
    answer({ ...SMART_GUARD, more: ["gluroo"] });
    show(PlanMap, {});
    expect(document.querySelector("[data-left-off]")!.textContent).toContain(
      "does not send therapy settings, so enter them in Nocturne."
    );
  });

  it("say first to turn off an account that the person turned on before", async () => {
    answer({ more: ["gluroo"] });
    guide.reachMap();
    finishAll();
    const before = guide.done.filter((id) => id.startsWith("gluroo/"));
    expect(before.length).toBeGreaterThan(2);
    show(PlanMap, {});
    expect(card()).toBeNull();
    guide.answer("more", ["gluroo", "nocturneremote"]);
    show(PlanMap, {});
    expect(card()!.textContent).toContain(
      "Do this on the day that you connect Nocturne Remote, before you connect it"
    );
    expect(card()!.textContent).toContain(
      "Until Nocturne Remote is connected, Nocturne shows no new doses."
    );
    expect(notes()).toBe(0);
    expect(guide.complete).toBe(false);
    finishAll();
    show(PlanMap, {});
    expect(card()!.textContent).toContain("Do this now");
    expect(guide.complete).toBe(false);
    await press("It is off now");
    expect(card()).toBeNull();
    expect(notes()).toBe(1);
    expect(guide.complete).toBe(true);
    // The account is off, so its steps are to do again.
    guide.answer("more", ["gluroo"]);
    expect(guide.done.filter((id) => before.includes(id))).toEqual([]);
  });

  it("say it also for an account that is no answer any more", () => {
    for (const change of [{ more: ["tidepool"] }, { ...TANDEM, more: ["nothing"] }] as Answers[]) {
      guide.clear();
      answer({ more: ["gluroo"] });
      guide.reachMap();
      finishAll();
      answer(change.more ? { ...change } : {});
      show(PlanMap, {});
      expect(card()!.textContent).toContain(
        "Gluroo is on in Nocturne. In this plan, the doses come from"
      );
    }
    // Nothing else has the doses, or the account left them off.
    guide.answer("insulin", ["pen"]);
    expect(guide.stillOn).toEqual([]);
    guide.clear();
    answer({ ...TANDEM, more: ["tidepool"] });
    finishAll();
    guide.answer("more", ["nothing"]);
    expect(guide.stillOn).toEqual([]);
  });

  const GLUROO_ON = ["add-connector", "enter-account", "turn-on-connector", "check-active"].map(
    (kind) => `gluroo/${kind}`
  );

  it("keep the glucose of an account until the new source has a reading", async () => {
    answer({ ...TANDEM, more: ["gluroo"] });
    guide.reachMap();
    guide.done = [...GLUROO_ON];
    show(PlanMap, {});
    expect(card()!.textContent).toContain(
      "Do this on the day that you connect Tandem Source, before you connect it"
    );
    expect(card()!.textContent).toContain("Leave only “Sync glucose” on");
    expect(card()!.textContent).toContain("before the first reading from Dexcom shows");
    expect(control("It is off now")).toBeUndefined();
    show(OnePage, {});
    expect(card()!.textContent).toContain("Leave only “Sync glucose” on");
    expect(notes()).toBe(0);
    show(PlanMap, {});
    await press("Only “Sync glucose” is on now");
    expect(card()).toBeNull();
    // Dexcom has a reading, so the last switch goes off too.
    finishAll();
    show(PlanMap, {});
    expect(card()!.textContent).toContain("Turn Gluroo off in Nocturne");
    expect(card()!.textContent).toContain("Another source shows the glucose");
    await press("It is off now");
    expect(card()).toBeNull();
    expect(guide.done.some((id) => id.startsWith("gluroo/"))).toBe(false);
  });

  it("never ask to turn off the only glucose of the plan", async () => {
    answer({ glucose: ["dexcom-one-plus"], more: ["gluroo"] });
    guide.reachMap();
    finishAll();
    answer({ ...TANDEM, glucose: ["dexcom-one-plus"], more: ["nothing"] });
    show(PlanMap, {});
    const text = card()!.textContent!;
    expect(text).toContain(
      "Do this on the day that you connect Tandem Source, before you connect it"
    );
    expect(text).toContain(
      "No other source in this plan has the glucose, so do not turn Gluroo off."
    );
    expect(text).toContain(
      "Until Tandem Source is connected, Nocturne shows no new doses. This changes nothing on the pump."
    );
    expect(text).toContain("Keep the alarms of");
    await press("Only “Sync glucose” is on now");
    expect(guide.stillOn).toEqual([]);
    finishAll();
    expect(guide.stillOn).toEqual([]);
  });

  it("name the step of an account that stays in the plan, before the new source", async () => {
    answer({ more: ["tidepool"] });
    guide.reachMap();
    finishAll();
    answer({ ...TANDEM, more: ["tidepool"] });
    show(PlanMap, {});
    expect(card()!.textContent).toContain("Turn off the insulin and the carbs of Tidepool");
    expect(card()!.textContent).toContain(
      "Do this on the day that you connect Tandem Source, before you connect it"
    );
    await press("Open this step");
    expect(opened().at(-1)).toBe("step/tidepool/enter-account/glucose+insulin+carbs");
    guide.finish(guide.find("tidepool/enter-account/glucose+insulin+carbs")!.step);
    expect(guide.stillOn).toEqual([]);
  });

  it("leave the glucose on in that step too, while no other source shows it", () => {
    answer({ glucose: [], more: ["tidepool"] });
    guide.reachMap();
    finishAll();
    answer({ ...TANDEM, more: ["tidepool"] });
    showStep("tidepool/enter-account/glucose+insulin+carbs");
    expect(body()).toContain("leave only “Sync glucose” and “Sync manual BG” on.");
    expect(body()).toContain("Leave “Sync glucose” on until the first reading from Dexcom shows.");
  });

  it("say to turn the switches on again in an account that comes back", () => {
    answer({ ...TANDEM, more: ["nothing"] });
    guide.reachMap();
    finishAll();
    guide.leftGlucoseOn("tandem");
    showStep("tandem/enter-account");
    expect(body()).toContain("Make sure that all the switches that start with “Sync” are on.");
  });

  it("say that Nightscout is still on for a person who starts without it", async () => {
    answer({ start: ["nightscout"] });
    guide.reachMap();
    finishAll();
    guide.done = guide.done.filter((id) => !id.endsWith("turn-off-nightscout-connector"));
    answer();
    show(PlanMap, {});
    const later = () => document.querySelector("[data-for-later]");
    for (const page of [PlanMap, OnePage]) {
      show(page, {});
      expect(card()).toBeNull();
      expect(later()!.textContent).toContain(
        "Leave it on until the first reading from Dexcom shows."
      );
      expect(later()!.textContent).toContain("The Nightscout site can stay on.");
      expect(later()!.textContent.includes("This plan tells you when.")).toBe(page === PlanMap);
    }
    expect(control("It is off now")).toBeUndefined();
    finishAll();
    show(PlanMap, {});
    expect(later()).toBeNull();
    expect(card()!.textContent).toContain("Turn the Nightscout connection off");
    await press("It is off now");
    expect(card()).toBeNull();
    // The setup of the site does not start again, and Nightscout can come back.
    expect(steps()).not.toContain("hosted/open-site");
    guide.answer("start", ["nightscout"]);
    expect(guide.isDone(guide.find("nightscout/connect-nightscout")!.step)).toBe(false);
  });

  it("keep the setup of a site that the person runs, when Nightscout is off", () => {
    answer({ start: ["nightscout"], hosting: ["self-hosted"] });
    guide.reachMap();
    finishAll();
    guide.turnedOff("nightscout");
    answer({ hosting: ["hosted"] });
    expect(guide.done).toContain("nocturne+self-hosted/skip-source-in-setup");
    expect(guide.done).not.toContain("hosted+nocturne/skip-source-in-setup");
  });

  it("say to turn the switches on again for a plan that wants the doses from there", async () => {
    answer({ start: ["nightscout"] });
    guide.reachMap();
    for (const { id } of ["get-ready", "site", "first-reading"].flatMap(
      (part) => guide.plan.chapters.find((chapter) => chapter.id === part)!.steps
    )) {
      guide.finish(guide.find(id)!.step);
    }
    answer({ start: ["new"], more: ["tidepool"] });
    show(PlanMap, {});
    await press("Only “Sync glucose” is on now");
    answer({ start: ["nightscout"], more: ["nothing"] });
    show(PlanMap, {});
    expect(card()!.textContent).toContain("Turn on the switches of Nightscout again");
    expect(guide.complete).toBe(false);
    await press("All the switches are on now");
    expect([card(), guide.stillOn]).toEqual([null, []]);
  });

  it("keep the step of an account done when its switches go on after Nightscout", () => {
    answer({ start: ["nightscout"], more: ["tidepool"] });
    guide.reachMap();
    finishAll();
    expect(guide.done).toContain("tidepool/enter-account/glucose");
    expect(guide.complete).toBe(true);
  });

  it("open the switches again that no step turned on when Nightscout went off", () => {
    answer({ start: ["nightscout"], more: ["tidepool"] });
    guide.reachMap();
    const ofTidepool = () =>
      guide.plan.chapters
        .flatMap((chapter) => chapter.steps)
        .filter(({ product }) => product === "tidepool");
    const entered = () => ofTidepool().find(({ kind }) => kind === "enter-account")!;
    for (const step of ofTidepool()) guide.finish(step);
    expect(entered().leavesOff!.some((each) => each.untilNightscoutIsOff)).toBe(true);
    expect(guide.isDone(entered())).toBe(true);
    guide.answer("more", ["nothing"]);
    finishAll();
    guide.answer("more", ["tidepool"]);
    expect(guide.isDone(entered())).toBe(false);
    expect(entered().leavesOff!.map(({ kind }) => kind)).toEqual(["glucose"]);
  });

  it("connect Gluroo after Nightscout is off, also when nothing reads the new sensor", () => {
    answer({ ...TANDEM, start: ["nightscout"], more: ["nothing"] });
    guide.reachMap();
    finishAll();
    answer({ start: ["nightscout"], glucose: ["dexcom-one-plus"], more: ["gluroo"] });
    expect(guide.plan.glucoseBy).toBe("gluroo");
    expect(steps()).toContain("gluroo+nightscout/turn-on-connector");
    guide.leaveOpen("glucose");
    expect(steps()).toContain("gluroo+nightscout/turn-on-connector");
  });

  it("do not name Nightscout in the step of an account after it is off", () => {
    answer({ start: ["nightscout"], more: ["gluroo"] });
    guide.reachMap();
    finishAll();
    guide.answer("more", ["gluroo", "tidepool"]);
    const { step } = guide.plan.chapters
      .flatMap((chapter) => chapter.steps.map((each) => ({ step: each })))
      .find((each) => each.step.product === "tidepool" && each.step.kind === "enter-account")!;
    expect([...new Set(step.leavesOff!.map(({ by }) => by))]).not.toContain("nightscout");
    showStep(step.id);
    expect(body()).toContain("The other data comes from Dexcom and Gluroo.");
    expect(body()).not.toContain("Nightscout");
  });

  it("keep in a link what is on and is no answer any more", () => {
    answer({ more: ["gluroo"] });
    guide.reachMap();
    finishAll();
    answer({ ...TANDEM, more: ["nothing"] });
    const before = guide.stillOn;
    expect(before).toHaveLength(1);
    guide.adopt(readCopy(copyFragment(guide))!);
    expect(guide.stillOn).toEqual(before);
  });

  it("put the card below the next part until the new source is the next part", async () => {
    answer({ more: ["tidepool"] });
    guide.reachMap();
    finishAll();
    guide.done = guide.done.filter((id) => id.startsWith("tidepool/"));
    answer({ ...TANDEM, more: ["tidepool"] });
    const isFirst = (one: Element, other: Element) =>
      (one.compareDocumentPosition(other) & Node.DOCUMENT_POSITION_FOLLOWING) !== 0;
    const part = (page: string) =>
      [...document.querySelectorAll("h2")].find(({ textContent }) => textContent.includes(page))!;
    show(PlanMap, {});
    expect(isFirst(document.querySelector("#map-next")!, card()!)).toBe(true);
    show(OnePage, {});
    expect(isFirst(part("See the first reading"), card()!)).toBe(true);
    expect(isFirst(card()!, part("Add the insulin"))).toBe(true);
    expect(card()!.textContent).toContain("Do the step about the sign-in of Tidepool again.");
    for (const chapter of guide.plan.chapters) {
      if (chapter.id === "insulin") break;
      for (const step of chapter.steps) guide.finish(step);
    }
    expect(guide.next?.id).toBe("insulin");
    show(PlanMap, {});
    expect(isFirst(card()!, document.querySelector("#map-next")!)).toBe(true);
    // The end of a part does not lead past the card.
    show(ChapterDone, { chapter: guide.plan.chapters.find(({ id }) => id === "first-reading")! });
    expect(document.querySelector("[data-card-first]")!.textContent).toContain("of Tidepool");
    expect(control("Continue")).toBeUndefined();
    await press("Open my plan");
    expect(opened().at(-1)).toBe("map");
  });

  it("leave the glucose of an account on that the first-run setup connected", () => {
    const sensor: Answers = { glucose: ["guardian-4"], more: ["nothing"] };
    answer({ ...SMART_GUARD, ...sensor });
    guide.reachMap();
    finishAll();
    expect(steps().some((id) => id.startsWith("carelink/enter-account"))).toBe(false);
    answer({ ...sensor, insulin: ["pump"], pump: ["twiist"], runner: ["twiist Loop"] });
    expect(guide.stillOn.map(({ what, form }) => [what, form])).toEqual([["carelink", "glucose"]]);
  });

  const OFF = "nightscout/turn-off-nightscout-connector";
  const connectsIt = () =>
    guide.plan.chapters
      .flatMap((chapter) => chapter.steps)
      .find((step) => /^connect-nightscout/.test(step.kind) && !guide.isDone(step));

  it.each<[string, string, string, string, string]>([
    ["nightscout", "both", "gluroo", "glucose", "Leave only the glucose of Gluroo on"],
    ["both", "nightscout", "gluroo", "glucose", "Leave only the glucose of Gluroo on"],
    [
      "nightscout",
      "both",
      "nocturneremote",
      "step",
      "Turn off the insulin and the carbs of Nocturne Remote",
    ],
    ["nightscout", "both", "tidepool", "step", "Turn off the insulin and the carbs of Tidepool"],
    ["both", "nightscout", "tidepool", "step", "Turn off the insulin and the carbs of Tidepool"],
  ])(
    "stop the doses before Nightscout comes back: from %s to %s, with %s",
    (from, to, what, form, title) => {
      answer({ start: [from], glucose: ["dexcom-one-plus"], more: [what] });
      guide.reachMap();
      finishAll();
      guide.answer("glucose", ["dexcom-g7"]);
      finishAll();
      guide.answer("glucose", ["dexcom-one-plus"]);
      finishAll();
      expect(guide.done).toContain(OFF);
      expect(guide.stillOn).toEqual([]);
      answer({ start: [to], glucose: ["dexcom-one-plus"], more: [what] });
      expect(guide.cards.now).toMatchObject([
        { what, form, doses: "nightscout", dosesAreOn: false },
      ]);
      for (const page of [PlanMap, OnePage]) {
        show(page, {});
        expect(card()!.textContent).toContain(title);
        expect(card()!.textContent).toContain("before you connect it");
      }
      expect(guide.connections.connected).not.toContain("nightscout");
      const before = guide.stillOn;
      guide.adopt(readCopy(copyFragment(guide))!);
      expect(guide.stillOn).toEqual(before);
      if (form === "step") guide.finish(guide.find(before[0].step!)!.step);
      else guide.leftGlucoseOn(before[0].what);
      guide.finish(connectsIt()!);
      expect(guide.done).not.toContain(OFF);
      expect(guide.connections.connected).toContain("nightscout");
      expect(guide.stillOn.filter((each) => each.form !== "off")).toEqual([]);
    }
  );

  it("open the step that turns Nightscout off when it is on again beside the pump", () => {
    answer({ ...TANDEM, start: ["nightscout"] });
    guide.reachMap();
    finishAll();
    const again = guide.find("hosted+nightscout/connect-nightscout-in-setup")!.step;
    // To look at a finished step again connects nothing.
    guide.finish(again);
    expect(guide.done).toContain(OFF);
    answer({ ...TANDEM, start: ["both"] });
    expect(guide.done).toContain(OFF);
    guide.finish(connectsIt()!);
    for (const id of [OFF, "nightscout/stop-nightscout"]) {
      expect(guide.isDone(guide.find(id)!.step)).toBe(false);
    }
  });

  it("do not offer Gluroo while the person leaves Nightscout for later", () => {
    answer({ start: ["nightscout"], more: ["gluroo"] });
    guide.reachMap();
    finishAll();
    expect(guide.picture.sends.map(({ id }) => id)).not.toContain("nightscout");
    answer({ start: ["both"], more: ["gluroo"] });
    expect(guide.picture.sends.map(({ id }) => id)).toContain("nightscout");
    guide.leftGlucoseOn("gluroo");
    guide.setAside(guide.next!);
    expect(guide.next).toBeUndefined();
  });

  it("move the focus to what is next when a card is done", async () => {
    answer({ more: ["gluroo", "tidepool"] });
    guide.reachMap();
    finishAll();
    answer({ ...TANDEM, more: ["nothing"] });
    show(PlanMap, {});
    await press("It is off now");
    await vi.waitFor(() => expect(document.activeElement?.id).toBe("map-next"));
  });

  it("name the account that took over after a move", async () => {
    answer({ start: ["nightscout"], more: ["gluroo"] });
    guide.reachMap();
    finishAll();
    guide.answer("more", ["gluroo", "nocturneremote"]);
    show(PlanMap, {});
    expect(card()!.textContent).toContain("the doses come from Nocturne Remote");
    await press("It is off now");
    expect([card(), notes()]).toEqual([null, 1]);
    expect(document.querySelector("[data-left-off]")!.textContent).not.toContain("Nightscout");
  });

  it.each<[string, Answers, boolean]>([
    ["another sensor", { glucose: ["dexcom-one-plus"] }, false],
    ["a pump without a way", { insulin: ["pump"], pump: ["equil"], runner: ["by-hand"] }, false],
    ["no other source", { more: ["nothing"] }, false],
    ["Tidepool in its place", { more: ["tidepool"] }, true],
    ["a pump with an account", TANDEM, true],
  ])("do not count Nightscout after a move, with %s", (_name, change, isOn) => {
    answer({ start: ["nightscout"], more: ["gluroo"] });
    guide.reachMap();
    finishAll();
    for (const [id, options] of Object.entries(change)) guide.answer(id as QuestionId, options);
    show(PlanMap, {});
    expect(card() !== null).toBe(isOn);
    if (!isOn) expect(notes()).toBe(0);
  });

  /** What is true only while Nightscout sends. */
  const NEEDS_NIGHTSCOUT =
    /(?:keep|leave) Nightscout on|only (?:from|if|through) Nightscout|Nightscout can (?:stay|send)|(?:still|can) use (?:only )?Nightscout|from (?:[\w ]+ and )?Nightscout\.|until (?:that step|Nightscout is off)|sends to Nightscout|Nightscout already sends|Nightscout sends/i;
  const moved = (more: Answers = {}) => {
    guide.clear();
    answer({ start: ["nightscout"], ...more });
    guide.reachMap();
    finishAll();
    expect(guide.plan.nightscoutIsOff).toBe(true);
  };
  const ending = () => endingOf(guide).lines.join(" ");
  const EQUIL: Answers = { insulin: ["pump"], pump: ["equil"], runner: ["by-hand"] };

  it.each<[string, Answers, Answers]>([
    ["a pump without a way", { more: ["gluroo"] }, EQUIL],
    ["a pump without a way, and nothing else", {}, EQUIL],
    [
      "a sensor without a way, with no phone and no app",
      {},
      { glucose: ["dexcom-one-plus"], phone: ["none"], app: [NO_APP] },
    ],
    [
      "the same sensor with Gluroo and a pump",
      { ...TANDEM, more: ["gluroo"] },
      { glucose: ["dexcom-one-plus"], phone: ["none"], app: [NO_APP] },
    ],
    ["a sensor without a way", {}, { glucose: ["dexcom-one-plus"] }],
  ])("do not say to keep Nightscout on after it is off, with %s", (_name, before, change) => {
    moved(before);
    for (const [id, options] of Object.entries(change)) guide.answer(id as QuestionId, options);
    for (const page of [PlanMap, OnePage]) {
      show(page, {});
      expect(text()).not.toMatch(NEEDS_NIGHTSCOUT);
      expect(text()).toMatch(/do not expect/i);
    }
    expect(ending()).not.toMatch(NEEDS_NIGHTSCOUT);
    expect(ending()).toMatch(/do not expect/i);
    expect(JSON.stringify(guide.picture.sends)).not.toMatch(/Nightscout/);
  });

  const CHANGES: Readonly<Record<string, Answers[]>> = {
    sensor: [
      ...matrix.sensors.map(({ id }) => ({ glucose: [id] })),
      { glucose: ["meter"] },
      { glucose: [] },
    ],
    pump: matrix.pumps.flatMap(({ id }) =>
      systemOptions(id).map((option) => ({ insulin: ["pump"], pump: [id], runner: [option.id] }))
    ),
    answer: [
      { insulin: ["pump"], pump: [], runner: [] },
      { insulin: [] },
      { phone: ["none"] },
      { phone: ["android"], glucose: ["dexcom-one-plus"], more: ["nightscout-uploader"] },
      { who: ["helper"] },
      { who: ["caregiver"] },
      { people: ["family"] },
      { places: ["computer"], displays: ["windows-tray"] },
      { places: ["phone"], displays: ["sugarmate"] },
      ...MORE_SOURCES.map((id) => ({ more: [id] })),
      { more: ["nocturneremote", "gluroo", "tidepool"] },
    ],
  };
  const MOVED: Readonly<Record<string, Answers>> = {
    "nothing else": {},
    Gluroo: { more: ["gluroo"] },
    "a t:slim": TANDEM,
  };

  describe.each(Object.keys(MOVED))("after Nightscout is off, with %s", (start) => {
    it.each(Object.keys(CHANGES))("say nothing that needs it with another %s", (group) => {
      const before = MOVED[start];
      moved(before);
      const { answers, done } = guide;
      const copy = JSON.stringify({ answers, open: [], done, aside: [], mapped: true });
      for (const change of CHANGES[group]) {
        guide.adopt(JSON.parse(copy));
        for (const [id, options] of Object.entries(change)) guide.answer(id as QuestionId, options);
        const { plan, stepReader } = guide;
        const said = [
          ending(),
          guide.unreadable,
          JSON.stringify(guide.picture),
          ...plan.leftOut.flatMap(leftOutText),
          ...plan.covered.flatMap(({ by }) => (by === "nightscout" ? "Nightscout sends" : [])),
          ...plan.chapters
            .filter(({ status }) => status !== "to-do")
            .map((chapter) => chapterWait(chapter, guide.hasNightscout)),
          ...plan.chapters.flatMap(({ id, steps }) =>
            steps
              .filter((step) => !guide.isDone(step))
              .flatMap((step) => {
                const { title, body, sees, calm, fixes } = stepText(step, id, stepReader);
                return [title, ...body, sees, calm, ...fixes.map(({ fix }) => fix)];
              })
          ),
        ].filter((line) => line !== undefined);
        const wrong = said.filter((line) => NEEDS_NIGHTSCOUT.test(line));
        expect(wrong, JSON.stringify({ before, change })).toEqual([]);
      }
    });
  });

  it("do not say that glucose shows before a new sensor is connected", () => {
    moved();
    expect(guide.glucoseShows).toBe(true);
    guide.answer("glucose", ["libre3-plus"]);
    expect(guide.plan.glucoseBy).toBe("librelinkup");
    expect(guide.glucoseShows).toBe(false);
    finishAll();
    expect(guide.glucoseShows).toBe(true);
  });

  it.each([
    ["the plan", PlanMap],
    ["the printed page", OnePage],
    ["the end of the part", ChapterDone],
  ])("do not say on %s to stop before a new sensor is connected", (_name, page) => {
    moved();
    const look = () => {
      const chapter = guide.plan.chapters.find(({ id }) => id === "first-reading")!;
      if (page === ChapterDone) show(ChapterDone, { chapter });
      else show(page as typeof PlanMap, {});
      return text();
    };
    const SHOWS = /Glucose shows in Nocturne/;
    expect(look()).toMatch(SHOWS);
    guide.answer("glucose", ["libre3-plus"]);
    expect(look()).not.toMatch(SHOWS);
    expect(text()).not.toMatch(/you can stop here/i);
    expect(text()).toContain("You saw the first reading.");
    finishAll();
    expect(look()).toMatch(SHOWS);
  });

  it("say that no glucose shows when Nightscout had the only one", () => {
    moved();
    guide.answer("glucose", ["dexcom-one-plus"]);
    for (const page of [PlanMap, OnePage]) {
      show(page, {});
      expect(text()).not.toContain("Glucose shows in Nocturne.");
    }
  });

  it("do not offer to keep Nightscout after it is off and before the part is complete", () => {
    moved();
    guide.done = guide.done.filter((id) => !/(?:export|stop)-nightscout$/.test(id));
    expect(ending()).not.toMatch(NEEDS_NIGHTSCOUT);
  });

  it("keep the warning of a move to one sheet of paper", () => {
    answer({ start: ["nightscout"], ...EQUIL });
    show(OnePage, {});
    expect(text()).toContain("If Nightscout does not have it, do not expect it in Nocturne.");
    expect(text()).not.toContain("Turn Nightscout off");
    guide.answer("glucose", []);
    show(OnePage, {});
    expect(text()).toContain("What measures your glucose?");
    expect(text()).not.toContain("Turn Nightscout off");
  });

  it("say that the glucose has no source when Nightscout was the last one", () => {
    answer({ ...TANDEM, start: ["nightscout"], more: ["gluroo"] });
    guide.reachMap();
    finishAll();
    guide.answer("glucose", ["dexcom-one-plus"]);
    for (const page of [PlanMap, OnePage]) {
      show(page, {});
      const note = document.querySelector("[data-left-off]")!.textContent!;
      expect(note).toContain("Connect Gluroo only for the glucose.");
      expect(note).not.toContain("the glucose, the insulin");
      expect(text()).toContain("Only for the glucose");
      expect(text()).not.toContain("Already covered");
    }
  });

  it("know the last form of the step only", () => {
    answer({ ...TANDEM, glucose: ["dexcom-one-plus"], more: ["gluroo"] });
    finishAll();
    guide.answer("insulin", ["pen"]);
    guide.answer("glucose", ["dexcom-g7"]);
    guide.answer("start", ["nightscout"]);
    finishAll();
    answer(TANDEM);
    guide.answer("start", ["nightscout"]);
    guide.answer("more", ["gluroo"]);
    expect(guide.stillOn.map(({ what }) => what)).toEqual(["gluroo"]);
  });

  it("say nothing of the kind after a move that is complete", () => {
    answer({ start: ["nightscout"], more: ["gluroo"] });
    guide.reachMap();
    const last = () => guide.plan.chapters.find(({ id }) => id === "turn-off-nightscout")!;
    for (const chapter of guide.plan.chapters) {
      if (chapter.id !== "turn-off-nightscout") chapter.steps.forEach((step) => guide.finish(step));
    }
    expect(guide.complete).toBe(true);
    const off = last().steps.findIndex(({ kind }) => kind === "turn-off-nightscout-connector");
    last()
      .steps.slice(0, off + 1)
      .forEach((step) => guide.finish(step));
    // Nightscout is off and Gluroo is not on, so nothing brings the doses.
    expect(guide.complete).toBe(false);
    expect(guide.next?.id).toBe("turn-off-nightscout");
    expect(guide.nextStep(guide.next!)!.product).toBe("gluroo");
    finishAll();
    expect(guide.complete).toBe(true);
    expect(guide.connections.connected.has("gluroo")).toBe(true);
    show(PlanMap, {});
    expect([card(), notes()]).toEqual([null, 0]);
    expect(JSON.stringify(guide.picture)).not.toContain("After Nightscout is off");
    answer(TANDEM);
    show(PlanMap, {});
    expect(card()!.textContent).toContain("Turn Gluroo off in Nocturne");
  });

  it("name on paper what waits for an answer, and the question", () => {
    answer({ insulin: ["pump"], pump: [], more: ["gluroo", "tidepool", "oura"] });
    const waits = () =>
      [...document.querySelectorAll("[data-waits]")].map((line) =>
        line.textContent!.replace(/\s+/g, " ").trim()
      );
    show(OnePage, {});
    expect(waits()).toContainEqual(
      expect.stringMatching(
        /^Gluroo and Tidepool need an answer first\. Open the guide and answer: “/
      )
    );
    expect(waits()).toContainEqual(expect.stringMatching(/^It needs an answer first\. .*pump/));
    const parts = [...document.querySelectorAll("h2")].map((part) => part.textContent!.trim());
    const at = (name: string) => parts.findIndex((part) => part.startsWith(name));
    expect(at("Add the insulin")).toBe(at("Add more data") - 1);
    expect(text()).toContain("Oura: Nocturne does not get new data");
    guide.answer("more", ["gluroo"]);
    guide.answer("pump", ["tslim-x2"]);
    show(OnePage, {});
    expect(waits()).toContainEqual(expect.stringMatching(/^Gluroo needs an answer first\./));
    // The part of the pump has no steps yet.
    expect(waits()).toContainEqual(expect.stringMatching(/^It needs an answer first\./));
    guide.answer("runner", ["Control-IQ"]);
    show(OnePage, {});
    expect(waits()).toEqual([]);
  });

  it("do not say on paper that glucose shows while the plan asks for its way", () => {
    answer();
    show(OnePage, {});
    expect(text()).toContain("You can stop here");
    // Tandem Source has the glucose hours late, so the plan asks for the sensor.
    answer({ insulin: ["pump"], pump: ["tslim-x2"], runner: ["Control-IQ"], glucose: [] });
    show(OnePage, {});
    expect(text()).toContain("See the first reading");
    expect(text()).not.toContain("You can stop here");
  });

  it("name on paper each part that has no way yet", () => {
    answer({
      phone: ["android"],
      glucose: ["dexcom-one-plus"],
      insulin: ["pump"],
      pump: ["equil"],
      runner: ["by-hand"],
      more: ["nightscout-uploader"],
    });
    show(OnePage, {});
    const waits = () =>
      [...document.querySelectorAll("[data-waits]")].map((line) =>
        line.textContent!.replace(/\s+/g, " ").trim()
      );
    expect(waits()).toEqual([
      "It waits for a way to get this glucose into Nocturne.",
      "Nocturne may not get this data, so do not expect it in Nocturne.",
    ]);
    // Nightscout Uploader can send the glucose, so the person needs no other app.
    const doubt = document.querySelector("[data-unreadable]")!.textContent!;
    expect(doubt).toContain("If no other app or account sends");
    expect(doubt).not.toContain("Select an app");
    // Nightscout can have this data, and the guide does not know it.
    guide.answer("start", ["nightscout"]);
    show(OnePage, {});
    expect(waits()).toContain(
      "Nocturne can get this data only from Nightscout for now. If Nightscout does not have it, do not expect it in Nocturne. Keep Nightscout on."
    );
    // The app shows data and brings none.
    answer({ places: ["computer"], displays: ["windows-tray"] });
    show(OnePage, {});
    expect(waits()).toEqual([
      "Nocturne has no way for the Windows tray app yet. The other parts work without it.",
    ]);
    guide.answer("displays", ["windows-tray", "browser"]);
    show(OnePage, {});
    expect(waits()).toHaveLength(1);
  });

  it("are open again after each change of the switches", () => {
    answer({ more: ["tidepool"] });
    const isDone = () => guide.isDone(guide.find(now())!.step);
    const now = () => steps().find((id) => id.startsWith("tidepool/enter-account"))!;
    const finish = () => guide.finish(guide.find(now())!.step);
    finish();
    expect(isDone()).toBe(true);
    guide.answer("more", ["gluroo", "tidepool"]);
    expect(isDone()).toBe(false);
    finish();
    guide.answer("more", ["tidepool"]);
    expect(isDone()).toBe(false);
  });

  it("say nothing of the kind when nothing else brings the data", () => {
    answer({ glucose: [], more: ["gluroo"] });
    showStep("gluroo/enter-account");
    expect(body()).not.toContain("turn off");
    expect(body()).toContain("Make sure that all the switches that start with “Sync” are on.");
  });

  it("say the name that Nocturne gives to the readings of Nightscout Uploader", () => {
    answer({ phone: ["android"], glucose: ["meter"], app: [], more: ["nightscout-uploader"] });
    showStep("nightscout-uploader/enter-site-in-app");
    expect(body()).toContain("For example: https://KEY@home.example.com/api/v1");
    expect(body()).toContain("your Nocturne site in the place of home.example.com");
    expect(control("Copy")).toBeUndefined();
    docsSite.set("glucose.example.org");
    flushSync();
    expect(body()).toContain("https://KEY@glucose.example.org/api/v1");
    expect(body()).not.toContain("home.example.com");
    expect(control("Copy")).toBeDefined();
    // Paper has no address of a person unless they want it.
    show(OnePage, {});
    expect(text()).toContain("your Nocturne site in the place of home.example.com");
    expect(text()).not.toContain("glucose.example.org");
    showStep("nightscout-uploader/check-active");
    expect(body()).toContain("The word Active beside Dexcom.");
  });

  it("have no button to the person's own site for the token of another one", () => {
    answer({ more: ["nocturneremote"] });
    showStep("nocturneremote/create-read-token");
    expect(body()).toContain("All health data");
    expect(document.querySelector("a[href*='settings/connectors']")).toBeNull();
  });
});

describe("the switches of an account", () => {
  /** The labels of Nocturne, which are in a file that only the app can import. */
  const labels = new Map(
    [
      ...readFileSync("../app/src/lib/config/connector-property-labels.svelte.ts", "utf8").matchAll(
        /^ {4}Sync(\w+): \{\s+label: "([^"]+)"/gm
      ),
    ].map(([, type, label]) => [type, label])
  );
  const connectors = CONNECTOR_SOURCES.filter(({ id }) => MORE_SOURCES.some((more) => more === id));
  const accounts = connectors.filter(({ id }) => product(id).role === "account");

  /** No page has a switch for them. */
  const NO_SWITCH = ["PatientInsulins", "PatientDevices"];

  it("are all kept on or turned off on purpose", () => {
    expect(accounts.length).toBeGreaterThan(2);
    for (const { id, dataTypes } of accounts) {
      for (const type of dataTypes.filter((each) => !NO_SWITCH.includes(each))) {
        expect(labels.get(type), `${id} ${type}`).toBeDefined();
        expect(syncSwitches()[type]?.label, `${id} ${type}`).toBe(labels.get(type));
      }
    }
  });

  /** The connectors that are built on the one of Nightscout, and the types of their treatments. */
  const CONNECTORS = "../../../Connectors";
  const code = globSync(`${CONNECTORS}/*/{Services,Configurations}/*.cs`).map((file) =>
    readFileSync(file, "utf8")
  );
  const batchTypes = code
    .flatMap((file) => [
      ...(/class NightscoutTreatmentSwitches\b[\s\S]*?\bTypes =\s*\[([^\]]*)\]/.exec(file) ?? []),
    ])
    .slice(1)
    .flatMap((list) => [...list.matchAll(/SyncDataType\.(\w+)/g)].map(([, type]) => type));
  /** Each class that has that base, also through another connector. */
  const batchServices = (base: string): string[] =>
    code.flatMap((file) => {
      const [, name] =
        new RegExp(`class (\\w+)(?:\\([^{]*?\\))?\\s*:\\s*${base}\\b`).exec(file) ?? [];
      return name ? [file, ...batchServices(name)] : [];
    });
  const batchConnectors = batchServices("NightscoutConnectorServiceBase").map((file) => {
    const [, settings] = /ConnectorServiceBase<(?!TConfig>)(\w+)>/.exec(file) ?? [];
    const own = code.find((other) => new RegExp(`class ${settings}\\b`).test(other)) ?? "";
    return /ConnectorRegistration\(\s*"([^"]+)"/.exec(own)?.[1].toLowerCase();
  });

  it("has Nightscout and each connector that is built on it in the list of one batch", () => {
    expect(batchTypes).toContain("Boluses");
    expect(batchConnectors).toEqual(expect.arrayContaining(["nightscout", "gluroo"]));
    for (const id of batchConnectors) {
      expect(CONNECTOR_SOURCES.map((source) => source.id as string)).toContain(id);
    }
    expect([...ONE_BATCH].sort()).toEqual([...new Set(batchConnectors)].sort());
  });

  it("are off for each treatment of such a connector beside another source of the doses", () => {
    const accounts = MORE_SOURCES.filter((id) => product(id).role === "account");
    const choices = [
      ...accounts.map((id) => [id]),
      [accounts[0], accounts[1]],
      accounts.slice(1),
      accounts,
    ];
    const pumps = [
      { insulin: ["pen"] },
      ...matrix.pumps.flatMap(({ id }) =>
        systemOptions(id).map((option) => ({ insulin: ["pump"], pump: [id], runner: [option.id] }))
      ),
    ];
    let seen = 0;
    for (const start of ["new", "nightscout"]) {
      for (const device of pumps) {
        for (const glucose of ["dexcom-g7", "dexcom-one-plus", "meter"]) {
          for (const more of choices) {
            const answers = { ...ANSWERS, ...device, start: [start], glucose: [glucose], more };
            const plan = planOf(readAnswers(answers), []);
            const entered = plan.chapters.flatMap(({ id, steps }) =>
              steps
                .filter(
                  (step) => step.kind === "enter-account" && more.some((m) => m === step.product)
                )
                .map((step) => ({ step, afterNightscout: id === "turn-off-nightscout" }))
            );
            for (const { step, afterNightscout } of entered) {
              if (!batchConnectors.some((id) => id === step.product)) continue;
              seen++;
              const others =
                plan.sources.insulin !== undefined ||
                (start === "nightscout" && !afterNightscout) ||
                entered.some(
                  (other) => other.step !== step && keepsOn(other.step).includes("Boluses")
                );
              const on = keepsOn(step).filter((type) => batchTypes.includes(type));
              if (others) expect(on, JSON.stringify(answers)).toEqual([]);
            }
          }
        }
      }
    }
    expect(seen).toBeGreaterThan(20);
  });

  it("are not in the guide for a service that brings no doses", () => {
    const doses = Object.entries(syncSwitches()).filter(
      ([, { goesWith }]) => goesWith !== "nothing"
    );
    for (const { id, dataTypes } of connectors.filter((each) => !accounts.includes(each))) {
      const risky = doses.filter(([type]) => dataTypes.some((known) => known === type));
      expect(risky, id).toEqual([]);
    }
  });
});

describe("the small words", () => {
  const misfit = (more: Answers = {}) => {
    answer({ more: ["nightscout-uploader"], phone: ["iphone"], ...more });
    guide.reachMap();
  };

  it("name the phone for a screen reader when there is one note", () => {
    misfit();
    show(PlanMap, {});
    const words = control("Change this answer")!;
    expect(words.querySelector("[aria-hidden=true]")!.textContent).toBe("Change this answer");
    expect(words.querySelector(".sr-only")!.textContent!.trim()).toBe(
      "Change this answer: which phone shows the readings"
    );
  });

  it("keep the plan going without an app that is only an extra", () => {
    misfit();
    show(PlanMap, {});
    expect(document.querySelector("[data-misfit]")).toBeNull();
    expect(control("Start this part")).toBeDefined();
    expect(document.querySelector("[data-left-out]")!.textContent).toContain("Nightscout Uploader");
    finishAll();
    expect(guide.complete).toBe(true);
    show(OnePage, {});
    expect(text()).toContain("do not use it, and they are complete without it.");
    // Another app that does not fit is the next thing, without the extra one.
    misfit({ places: ["phone"], displays: ["nightwatch"] });
    show(PlanMap, {});
    const card = document.querySelector("[data-misfit]")!.textContent!;
    expect(card).toContain("Nightwatch");
    expect(card).not.toContain("Uploader");
    show(OnePage, {});
    expect(text()).toContain("do not use them. Before");
  });

  it("say it for one app to look at the glucose, and them for two", () => {
    answer({ more: ["nothing"], places: ["phone"], displays: ["nightwatch"] });
    show(OnePage, {});
    expect(text()).toContain("do not use it. Before");
    guide.answer("displays", ["nightwatch", "prelude"]);
    show(OnePage, {});
    expect(text()).toContain("do not use them. Before");
  });

  it.each(MORE_SOURCES.map((id) => [id] as [ProductId]))("say what %s adds", (id) => {
    answer({ phone: ["android"] });
    const option = guide.question("more").options.find((other) => other.id === id)!;
    expect(option.title).toBe(product(id).name);
    expect(option.description).toBeTruthy();
  });
});
